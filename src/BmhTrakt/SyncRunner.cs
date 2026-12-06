using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record Preview(ReadResult Read, IReadOnlyList<Change> Changes, string Message,
    SyncHealth TraktHealth = SyncHealth.Unknown, IReadOnlyList<string>? ResumeLines = null, bool RetrySuggested = false);
internal sealed record ManualScan(DateTimeOffset At, string Message, IReadOnlyList<string> Lines);
internal sealed record ObservedRound(DateTimeOffset At, IReadOnlyList<RecentItem> Items);

internal sealed class SyncRunner(LocalStore store, IRecentSource reader, TraktClient trakt)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    internal bool IsBusy => gate.CurrentCount == 0;
    public ManualScan? LastManual => store.GetJson<ManualScan>("last_manual_scan");
    private int manualRequested;
    public PendingMatches Mappings { get; } = new(store);
    private volatile bool writingPlayback;
    private int playbackRevision;
    internal bool WritingPlayback => writingPlayback;
    internal int PlaybackRevision => Volatile.Read(ref playbackRevision);
    public bool Live { get => store.Get("live") == "1"; set => store.Set("live", value ? "1" : null); }
    public event Action? DraftsChanged;

    public async Task WaitUntilIdleAsync()
    {
        await gate.WaitAsync();
        gate.Release();
    }

    public async Task<Preview?> RunAsync(ScanTrigger trigger, CancellationToken stop)
    {
        bool manual = trigger == ScanTrigger.Manual;
        if (manual && Interlocked.Exchange(ref manualRequested, 1) != 0) return null;
        try
        {
            if (manual) await gate.WaitAsync(stop);
            else if (!await gate.WaitAsync(0, stop)) return null;
            try
            {
                var input = RecentReader.InputStamp;
                var result = await ScanOnceAsync(trigger, input, stop);
                if (manual)
                {
                    var lines = result.ResumeLines?.ToList() ?? new();
                    if (result.RetrySuggested && Live)
                    {
                        lines.Add("本轮重试（重新读取两端进度）");
                        var first = result;
                        result = await ScanOnceAsync(trigger, input, stop);
                        if (result.ResumeLines is not null) lines.AddRange(result.ResumeLines);
                        result = result with { Message = $"首次：{first.Message} 重试：{result.Message}", ResumeLines = lines };
                    }
                    store.SetJson("last_manual_scan", new ManualScan(DateTimeOffset.Now, result.Message, lines));
                }
                return result;
            }
            finally { gate.Release(); }
        }
        finally { if (manual) Volatile.Write(ref manualRequested, 0); }
    }

    private async Task<Preview> ScanOnceAsync(ScanTrigger trigger, uint? input, CancellationToken stop)
    {
        var lines = new Dictionary<string, string>();
        var read = new ReadResult(false, "本轮失败", Array.Empty<RecentItem>());
        var live = Live;
        try
        {
            read = await Task.Run(() => reader.Read(trigger, stop), stop);
            var changes = new List<Change>();
            var note = read.Message;
            var now = DateTimeOffset.UtcNow;
            var rounds = live ? store.GetJson<List<ObservedRound>>("unprocessed") ?? new() : new List<ObservedRound>();
            if (read.Success && (rounds.Count == 0 || !rounds[^1].Items.SequenceEqual(read.Items)))
            {
                rounds.Add(new(now, read.Items));
                if (live) store.SetJson("unprocessed", rounds);
            }
            if (!trakt.IsAuthorized) note += " 登录 Trakt 后可读取云端续播。";
            var cloud = trakt.IsAuthorized ? await trakt.PlaybackAsync(stop) : new Dictionary<string, CloudPause>();
            var writes = store.GetJson<Dictionary<string, ResumeWrite>>("resume_writes") ?? new();
            CatalogResult? latest = null;
            if (rounds.Count > 0 && trakt.ClientId is not null)
            {
                var key = live ? "baseline" : "preview_baseline";
                IReadOnlyList<ListedItem>? prior = store.GetJson<List<ListedItem>>(key);
                for (int i = 0; i < rounds.Count; i++)
                {
                    if (live && !Live) break;
                    var round = rounds[i];
                    var catalog = await trakt.ResolveAsync(round.Items, stop);
                    if (live && !Live) break;
                    Mappings.Observe(round.Items, catalog.Unmatched);
                    var hasSnapshot = catalog.Items.Count > 0 || round.Items.Count == 0;
                    var delta = hasSnapshot && prior is not null
                        ? ResumeRules.Compare(prior, catalog.Items, catalog.Shows, round.At, writes).ToList() : new List<Change>();
                    if (read.Success && i == rounds.Count - 1)
                    {
                        latest = catalog;
                        foreach (var local in catalog.Items)
                        {
                            if (!cloud.TryGetValue(local.Media.Key, out var pause)) continue;
                            var action = ResumeRules.Decide(pause, local.Progress, writes.GetValueOrDefault(local.Media.Key));
                            if (action != ResumeAction.Export || writes.GetValueOrDefault(local.Media.Key) is { Saved: null })
                                delta.RemoveAll(c => !c.Inferred && c.Media.Key == local.Media.Key);
                            else if (local.Progress >= 1 && !delta.Any(c => c.Media.Key == local.Media.Key))
                            {
                                var show = catalog.Shows.GetValueOrDefault(local.Media.ShowId ?? -1);
                                delta.Add(new(local.Media, local.Progress, local.Progress >= SyncRules.Threshold(local.Media, show, round.At)));
                            }
                        }
                    }
                    changes.AddRange(delta);
                    var snapshot = hasSnapshot ? SyncRules.NextBaseline(prior, catalog.Items) : null;
                    if (live) store.SaveRound(snapshot, delta, round.At, rounds.Skip(i + 1).ToArray());
                    else if (snapshot is not null) store.SetJson(key, snapshot);
                    if (snapshot is not null)
                    {
                        if (prior is null) note += " 已建立基线。";
                        prior = snapshot;
                    }
                }
            }
            else if (read.Success) note += " 填写 Trakt Client ID 后可预览判定。";
            var resume = await ReconcilePlaybackAsync(cloud, latest, writes, trigger, live, input, now, lines, stop);
            note += resume.Message;
            var pending = Mappings.Read().Length;
            if (pending > 0) note += $" {pending} 条待匹配 Trakt。";
            foreach (var change in changes)
                lines.TryAdd(change.Media.Key, $"{change.Media.Label} · {(change.Watched ? "已看" : $"续播 {change.Progress:0.##}%")}");
            if (latest is not null)
            {
                foreach (var item in latest.Unmatched) lines.TryAdd(item.Key, $"{item.Display} · 等待匹配");
                foreach (var item in latest.Items) lines.TryAdd(item.Media.Key, $"{item.Media.Label} · 本机 {item.Progress:0.##}% · 无新增操作");
            }
            bool retry = resume.Retry;
            var health = SyncHealth.Unknown;
            if (live && Live)
            {
                DraftsChanged?.Invoke();
                var delivery = await SendPendingAsync(stop, outcomes: lines, cloudAdvanced: () => retry = true);
                health = delivery.Health == SyncHealth.Unknown && rounds.Count > 0
                    ? SyncHealth.Healthy : delivery.Health;
                note += $" 已上传 Trakt {delivery.Uploaded} 条。";
                if (delivery.Message is not null) note += " " + delivery.Message;
            }
            return new(read, changes, note, health, lines.Values.ToArray(), retry);
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            return new(read, Array.Empty<Change>(), $"{read.Message} {e.Message}",
                live && Live ? ProblemFor(e) : SyncHealth.Unknown, lines.Values.ToArray());
        }
    }

    private async Task<(bool Retry, string Message)> ReconcilePlaybackAsync(
        Dictionary<string, CloudPause> cloud, CatalogResult? latest, Dictionary<string, ResumeWrite> writes,
        ScanTrigger trigger, bool live, uint? input, DateTimeOffset now, Dictionary<string, string> lines, CancellationToken stop)
    {
        bool retry = false;
        int imported = 0, deferred = 0;
        if (live && latest is not null && trakt.IsAuthorized)
        {
            foreach (var key in writes.Keys.Except(cloud.Keys).ToArray()) writes.Remove(key);
            store.SetJson("resume_writes", writes);
        }
        var localItems = latest?.Items.ToDictionary(i => i.Media.Key);
        var queued = store.Queue().Where(j => j.Action == "pause").ToDictionary(j => j.Media.Key);
        foreach (var pause in cloud.Values)
        {
            var media = pause.Media;
            void Report(string line) => lines[media.Key] = line;
            var local = localItems?.GetValueOrDefault(media.Key);
            var action = ResumeRules.Decide(pause, local?.Progress, writes.GetValueOrDefault(media.Key));
            var label = $"{media.Label} · 爆米花 {(local is null ? "未知" : $"{local.Progress:0.##}%")} / Trakt {pause.Progress:0.##}%";
            if (latest is null) { Report(label + " · 等待本机读取"); deferred++; continue; }
            if (live && Live && local is not null && writes.GetValueOrDefault(media.Key) is { Saved: null } &&
                action is ResumeAction.Equal or ResumeAction.Export)
            {
                writes[media.Key] = new(action == ResumeAction.Equal ? pause.Progress : local.Progress, local.Progress);
                store.ResolveInterruptedResume(writes, local, action == ResumeAction.Export, now);
            }
            if (queued.TryGetValue(media.Key, out var outbound) && outbound.Value > pause.Progress + 0.005)
            {
                Report(label + $" · 本机待发送 {outbound.Value:0.##}%");
                continue;
            }
            if (action == ResumeAction.Equal)
            {
                Report(label + " · 已同步");
                continue;
            }
            if (action == ResumeAction.Export) { Report(label + " · 采用本机进度"); continue; }
            if (action == ResumeAction.MissingId) { Report(label + " · 缺少片源标识"); deferred++; continue; }
            if (!live || !Live) { Report(label + " · 将写入爆米花"); continue; }
            try
            {
                // Persist intent before opening: even an interrupted seek can reorder the recent list.
                void Opening()
                {
                    Interlocked.Increment(ref playbackRevision);
                    writingPlayback = true;
                    writes[media.Key] = new(pause.Progress);
                    store.SetJson("resume_writes", writes);
                }
                var saved = await Task.Run(() => reader.WriteResumeAsync(pause with { Media = local?.Media ?? media },
                    trigger, ct => trakt.LibraryTitlesAsync(media, ct), () => Live, Opening, input, stop), stop);
                var progress = saved.Card.Progress;
                writes[media.Key] = new(saved.LocalLeads ? progress : pause.Progress, progress);
                var previous = store.GetJson<List<ListedItem>>("baseline") ?? new();
                var item = new ListedItem(local?.Media ?? media, progress);
                store.SaveImport(writes, previous.Where(i => i.Media.Key != media.Key).Prepend(item).ToArray(), saved.Card, item.Media);
                if (saved.LocalLeads)
                {
                    var resolved = await trakt.ResolveAsync([saved.Card], stop);
                    var match = resolved.Items.SingleOrDefault(i => i.Media.Key == media.Key);
                    if (match is not null && Live)
                    {
                        var show = resolved.Shows.GetValueOrDefault(media.ShowId ?? -1);
                        store.SaveRound(null, [new(match.Media, progress, progress >= SyncRules.Threshold(match.Media, show, now))], now);
                    }
                }
                Report(label + $" · 已保存 {progress:0.##}%");
                imported++;
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                retry |= error is not PlaybackInterrupted && (writingPlayback || error is TimeoutException or System.IO.IOException);
                Report(label + " · 待处理：" + error.Message);
                deferred++;
            }
            finally { writingPlayback = false; Interlocked.Increment(ref playbackRevision); }
        }
        var note = cloud.Count == 0 ? "" : live ? $" 云端续播：已写入 {imported}，待处理 {deferred}。" : $" 预览了 {cloud.Count} 条云端续播。";
        if (deferred > 0 && lines.Values.FirstOrDefault(l => l.Contains("待处理：")) is { } problem)
            note += " " + problem;
        return (retry, note);
    }

    public async Task<DeliveryResult> SendPendingAsync(CancellationToken stop, bool acquire = false,
        Dictionary<string, string>? outcomes = null, Action? cloudAdvanced = null)
    {
        if (acquire) await gate.WaitAsync(stop);
        try
        {
            if (!Live) return new(SyncHealth.Unknown, "预览模式，记录留在本地。");
            if (!trakt.IsAuthorized) return new(SyncHealth.AuthorizationRequired, "等待 Trakt 授权。");
            var result = new DeliveryResult(SyncHealth.Unknown);
            Dictionary<string, CloudPause>? cloud = null;
            void Record(SyncJob job, string message)
            {
                if (outcomes is not null)
                    outcomes[job.Media.Key] = outcomes.GetValueOrDefault(job.Media.Key, job.Media.Label) + " · " + message;
            }
            int uploaded = 0;
            var jobs = store.Queue();
            foreach (var job in jobs)
            {
                if (!Live) break;
                try
                {
                    if (job.Action == "pause")
                    {
                        cloud ??= await trakt.PlaybackAsync(stop);
                        if (cloud.TryGetValue(job.Media.Key, out var pause) && pause.Progress >= job.Value - 0.005)
                        {
                            if (pause.Progress > job.Value + 0.005) cloudAdvanced?.Invoke();
                            Record(job, $"Trakt 已有 {pause.Progress:0.##}%");
                            store.Sent(job);
                            continue;
                        }
                    }
                    await trakt.DeliverAsync(job, stop);
                    store.Sent(job);
                    if (job.Action is "pause" or "watch") uploaded++;
                    Record(job, job.Action == "pause" ? $"已上传 Trakt {job.Value:0.##}%" : "Trakt 已确认");
                    if (result.Health == SyncHealth.Unknown) result = new(SyncHealth.Healthy);
                }
                catch (HttpRequestException e)
                {
                    Record(job, "等待重试：" + e.Message);
                    result = new(ProblemFor(e), $"Trakt 暂未保存 · {e.Message}");
                    if (e.StatusCode is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                        HttpStatusCode.TooManyRequests || (int)e.StatusCode >= 500) break;
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    Record(job, "等待重试：" + e.Message);
                    result = new(SyncHealth.TransferFailure, e.Message);
                }
            }
            foreach (var pending in store.Queue())
                Record(pending, "保留在待发队列");
            return result with { Uploaded = uploaded };
        }
        finally { if (acquire) gate.Release(); }
    }

    private static SyncHealth ProblemFor(Exception error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
            ? SyncHealth.AuthorizationRequired : SyncHealth.TransferFailure;

    public Task<bool> SaveMappingAsync(RecentItem item, string id, int? season, CancellationToken stop) => AccountOperationAsync(async () =>
    {
        var mapKey = "mapping:" + item.TitleKey;
        var seasonKey = "season:" + item.Key;
        var previous = store.Get(mapKey);
        var previousSeason = store.Get(seasonKey);
        var mapped = false;
        try
        {
            store.Set(mapKey, id);
            if (item.Season is null && season is not null) store.SetJson(seasonKey, season);
            var result = await trakt.ResolveAsync([item], stop);
            mapped = result.Items.Count > 0;
            if (mapped) Mappings.Observe([item], []);
            return mapped;
        }
        finally
        {
            if (!mapped)
            {
                store.Set(mapKey, previous);
                store.Set(seasonKey, previousSeason);
            }
        }
    }, stop);

    public async Task<T> AccountOperationAsync<T>(Func<Task<T>> operation, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try { return await operation(); }
        finally { gate.Release(); }
    }
}
