using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record Preview(ReadResult Read, IReadOnlyList<Change> Changes, string Message,
    SyncHealth TraktHealth = SyncHealth.Unknown, IReadOnlyList<string>? ResumeLines = null);
internal sealed record ObservedRound(DateTimeOffset At, IReadOnlyList<RecentItem> Items);

internal sealed class SyncRunner(LocalStore store, IRecentSource reader, TraktClient trakt)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    internal bool IsBusy => gate.CurrentCount == 0;
    public Preview? Last { get; private set; }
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
        if (!await gate.WaitAsync(0, stop)) return null;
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
                            if (action != ResumeAction.Export)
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
            var resume = await ReconcilePlaybackAsync(cloud, latest, writes, trigger, live, RecentReader.InputStamp, now, stop);
            note += resume.Message;
            var pending = Mappings.Read().Length;
            if (pending > 0) note += $" {pending} 条待匹配 Trakt。";
            Last = new(read, changes, note, ResumeLines: resume.Lines);
            if (live && Live)
            {
                DraftsChanged?.Invoke();
                var delivery = await SendPendingAsync(stop);
                var health = delivery.Health == SyncHealth.Unknown && rounds.Count > 0
                    ? SyncHealth.Healthy : delivery.Health;
                Last = Last with
                {
                    Message = delivery.Message is null ? Last.Message : Last.Message + " " + delivery.Message,
                    TraktHealth = health
                };
            }
            return Last;
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            return Last = new(read, Array.Empty<Change>(), $"{read.Message} {e.Message}",
                live && Live ? ProblemFor(e) : SyncHealth.Unknown);
        }
        finally { gate.Release(); }
    }

    private async Task<(List<string> Lines, string Message)> ReconcilePlaybackAsync(
        Dictionary<string, CloudPause> cloud, CatalogResult? latest, Dictionary<string, ResumeWrite> writes,
        ScanTrigger trigger, bool live, uint? input, DateTimeOffset now, CancellationToken stop)
    {
        var resumeLines = new List<string>();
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
            var local = localItems?.GetValueOrDefault(media.Key);
            var action = ResumeRules.Decide(pause, local?.Progress, writes.GetValueOrDefault(media.Key));
            var label = $"{media.Label} · 爆米花 {(local is null ? "未知" : $"{local.Progress:0.##}%")} / Trakt {pause.Progress:0.##}%";
            if (latest is null) { resumeLines.Add(label + " · 等待本机读取"); deferred++; continue; }
            if (queued.TryGetValue(media.Key, out var outbound) && outbound.Value > pause.Progress + 0.005)
            {
                resumeLines.Add(label + $" · 本机待发送 {outbound.Value:0.##}%");
                continue;
            }
            if (action == ResumeAction.Equal)
            {
                if (!live) resumeLines.Add(label + " · 已同步");
                continue;
            }
            if (action == ResumeAction.Export) { resumeLines.Add(label + " · 采用本机进度"); continue; }
            if (action == ResumeAction.MissingId) { resumeLines.Add(label + " · 缺少片源标识"); deferred++; continue; }
            if (!live || !Live) { resumeLines.Add(label + " · 将写入爆米花"); continue; }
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
                resumeLines.Add(label + $" · 已保存 {progress:0.##}%");
                imported++;
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                resumeLines.Add(label + " · 待处理：" + error.Message);
                deferred++;
            }
            finally { writingPlayback = false; Interlocked.Increment(ref playbackRevision); }
        }
        var note = cloud.Count == 0 ? "" : live ? $" 云端续播：已写入 {imported}，待处理 {deferred}。" : $" 预览了 {cloud.Count} 条云端续播。";
        if (deferred > 0 && resumeLines.FirstOrDefault(l => l.Contains("待处理：")) is { } problem)
            note += " " + problem;
        return (resumeLines, note);
    }

    public async Task<DeliveryResult> SendPendingAsync(CancellationToken stop, bool acquire = false)
    {
        if (acquire) await gate.WaitAsync(stop);
        try
        {
            if (!Live) return new(SyncHealth.Unknown, "预览模式，记录留在本地。");
            if (!trakt.IsAuthorized) return new(SyncHealth.AuthorizationRequired, "等待 Trakt 授权。");
            var result = new DeliveryResult(SyncHealth.Unknown);
            Dictionary<string, CloudPause>? cloud = null;
            foreach (var job in store.Queue())
            {
                if (!Live) break;
                try
                {
                    if (job.Action == "pause")
                    {
                        cloud ??= await trakt.PlaybackAsync(stop);
                        if (cloud.TryGetValue(job.Media.Key, out var pause) && pause.Progress >= job.Value - 0.005)
                        {
                            store.Sent(job);
                            continue;
                        }
                    }
                    await trakt.DeliverAsync(job, stop);
                    store.Sent(job);
                    if (result.Health == SyncHealth.Unknown) result = new(SyncHealth.Healthy);
                }
                catch (HttpRequestException e)
                {
                    result = new(ProblemFor(e), $"Trakt 暂未保存 · {e.Message}");
                    if (e.StatusCode is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                        HttpStatusCode.TooManyRequests || (int)e.StatusCode >= 500) break;
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    result = new(SyncHealth.TransferFailure, e.Message);
                }
            }
            return result;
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
