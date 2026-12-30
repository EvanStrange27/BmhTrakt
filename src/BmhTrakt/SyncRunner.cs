using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record Preview(ReadResult Read, IReadOnlyList<Change> Changes, string Message,
    SyncHealth TraktHealth = SyncHealth.Unknown, IReadOnlyList<string>? ResumeLines = null, bool RetrySuggested = false,
    IReadOnlyList<AudienceCandidate>? AudienceCandidates = null);
internal sealed record ManualScan(DateTimeOffset At, string Message, IReadOnlyList<string> Lines);
internal sealed record ObservedRound(DateTimeOffset At, IReadOnlyList<RecentItem> Items);

internal sealed partial class SyncRunner(LocalStore store, IRecentSource reader, TraktClient trakt)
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
                IDisposable? temporary = null;
                Preview result;
                try
                {
                    ReadResult? preparationFailure = null;
                    if (manual)
                    {
                        try { temporary = await Task.Run(() => reader.BeginManualScan(stop), stop); }
                        catch (Exception e) when (!stop.IsCancellationRequested)
                        {
                            preparationFailure = new(false, e.Message, [], true);
                        }
                    }
                    result = await ScanOnceAsync(trigger, input, stop, preparationFailure);
                    if (manual)
                    {
                        var lines = result.ResumeLines?.ToList() ?? new();
                        if (result.RetrySuggested && Live)
                        {
                            lines.Add("本轮重试（重新读取两端进度）");
                            var first = result;
                            result = await ScanOnceAsync(trigger, input, stop, preparationFailure);
                            if (result.ResumeLines is not null) lines.AddRange(result.ResumeLines);
                            result = result with
                            {
                                Message = $"首次：{first.Message} 重试：{result.Message}",
                                ResumeLines = lines,
                                AudienceCandidates = (first.AudienceCandidates ?? []).Concat(result.AudienceCandidates ?? [])
                                    .OrderBy(candidate => candidate.Priority)
                                    .DistinctBy(candidate => candidate.Media.Key).ToArray()
                            };
                        }
                        result = result with { ResumeLines = lines };
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    var error = new ReadResult(false, e.Message, [], true);
                    result = new(error, [], e.Message);
                }
                finally { if (temporary is not null) await Task.Run(temporary.Dispose); }
                if (manual) store.SetJson("last_manual_scan", new ManualScan(DateTimeOffset.Now, result.Message, result.ResumeLines ?? []));
                return result;
            }
            finally { gate.Release(); }
        }
        finally { if (manual) Volatile.Write(ref manualRequested, 0); }
    }

    private async Task<Preview> ScanOnceAsync(ScanTrigger trigger, uint? input, CancellationToken stop,
        ReadResult? preparationFailure)
    {
        var lines = new Dictionary<string, string>();
        var read = new ReadResult(false, "本轮失败", Array.Empty<RecentItem>());
        var live = Live;
        try
        {
            read = preparationFailure ?? await Task.Run(() => reader.Read(trigger, stop), stop);
            var changes = new List<Change>();
            var newDrafts = new List<Media>();
            var note = read.Message;
            var now = DateTimeOffset.UtcNow;
            var rounds = live ? store.GetJson<List<ObservedRound>>("unprocessed") ?? new() : new List<ObservedRound>();
            if (read.Success && (rounds.Count == 0 || !rounds[^1].Items.SequenceEqual(read.Items)))
            {
                rounds.Add(new(now, read.Items));
                if (live) store.SetJson("unprocessed", rounds);
            }
            if (live && !trakt.IsAuthorized)
                return new(read, [], note + " 等待 Trakt 授权后核对已看记录。", SyncHealth.AuthorizationRequired);
            if (!trakt.IsAuthorized) note += " 登录 Trakt 后可读取云端续播和核对已看记录。";
            var writes = store.GetJson<Dictionary<string, ResumeWrite>>("resume_writes") ?? new();
            var cached = store.GetJson<WatchedEpisodes>("cloud_watched_episodes");
            var activities = trakt.IsAuthorized ? await trakt.LastActivitiesAsync(stop) : (JsonElement?)null;
            var watched = activities is { } activity
                ? await trakt.WatchedEpisodesAsync(cached, stop, activity) : new WatchedEpisodes("", []);
            if (activities.HasValue && live && Live) store.ApplyWatchedEpisodes(watched, watched != cached, writes);
            Dictionary<string, int>? scores = null;
            if (activities is { } ratingActivity && live && Live)
            {
                try { scores = await RefreshPersonalRatingsAsync(ratingActivity, stop); }
                catch (Exception error) when (!stop.IsCancellationRequested)
                {
                    note += $" Trakt 个人评分待重试：{error.Message}";
                }
                note += await RefreshRatingHistoryAsync(ratingActivity, scores, stop);
            }
            var cloud = activities.HasValue ? await trakt.PlaybackAsync(stop) : new Dictionary<string, CloudPause>();
            CatalogResult? latest = null;
            IReadOnlyList<ListedItem>? previous = null;
            if (rounds.Count > 0 && trakt.ClientId is not null)
            {
                var key = live ? "baseline" : "preview_baseline";
                var seenKey = live ? "seen_shows" : "preview_seen_shows";
                IReadOnlyList<ListedItem>? prior = store.GetJson<List<ListedItem>>(key);
                var seen = store.GetJson<HashSet<int>>(seenKey) ?? [];
                // Include existing installations and verified cloud imports without
                // retroactively writing every show already on the user's device.
                void Remember(IReadOnlyList<ListedItem> items) =>
                    seen.UnionWith(SyncRules.EpisodeHeads(items).Where(p => p.Value.Progress > 0).Select(p => p.Key));
                if (prior is not null) Remember(prior);
                for (int i = 0; i < rounds.Count; i++)
                {
                    if (live && !Live) break;
                    var round = rounds[i];
                    var catalog = await trakt.ResolveAsync(round.Items, stop);
                    if (live && !Live) break;
                    Mappings.Observe(round.Items, catalog.Unmatched);
                    var hasSnapshot = catalog.Items.Count > 0 || round.Items.Count == 0;
                    var delta = hasSnapshot
                        ? ResumeRules.Compare(prior, catalog.Items, catalog.Shows, round.At, writes, seen).ToList() : new List<Change>();
                    if (read.Success && i == rounds.Count - 1)
                    {
                        latest = catalog;
                        previous = prior;
                        foreach (var local in catalog.Items)
                        {
                            if (watched.Contains(local.Media) || !cloud.TryGetValue(local.Media.Key, out var pause)) continue;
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
                    delta.RemoveAll(c => watched.Contains(c.Media));
                    changes.AddRange(delta);
                    var snapshot = hasSnapshot ? SyncRules.NextBaseline(prior, catalog.Items)
                        .Select(i => watched.Contains(i.Media) ? i with { Progress = 100 } : i).ToArray() : null;
                    if (snapshot is not null) Remember(catalog.Items);
                    if (live) newDrafts.AddRange(store.SaveRound(snapshot, delta, round.At, rounds.Skip(i + 1).ToArray(), scores, seen));
                    else if (snapshot is not null)
                    {
                        store.SetJson(key, snapshot);
                        store.SetJson(seenKey, seen);
                    }
                    if (snapshot is not null)
                    {
                        if (prior is null) note += " 已建立基线。";
                        prior = snapshot;
                    }
                }
            }
            else if (read.Success) note += " 填写 Trakt Client ID 后可预览判定。";
            if (latest is not null)
            {
                foreach (var item in latest.Items.Where(i => watched.Contains(i.Media)))
                    lines[item.Media.Key] = item.Media.Label + " · Trakt 已看完";
                foreach (var episode in latest.Shows.Values.SelectMany(show => show.Episodes)
                    .Where(e => watched.Contains(e) && cached?.Contains(e) != true))
                    lines[episode.Key] = episode.Label + " · Trakt 已看完";
            }
            var resume = await ReconcilePlaybackAsync(cloud, watched, latest, writes, trigger, live, input, now, lines, newDrafts, scores, stop);
            note += resume.Message;
            var pending = Mappings.Read().Select(m => m.Item.Key).ToHashSet();
            if (pending.Count > 0) note += $" {pending.Count} 条待匹配 Trakt。";
            foreach (var change in changes)
                lines.TryAdd(change.Media.Key, $"{change.Media.Label} · {(change.Inferred ? (live ? "补记已看" : "将补记已看") :
                    change.Watched ? "已看" : $"续播 {change.Progress:0.##}%")}");
            if (latest is not null)
            {
                foreach (var item in latest.Unmatched.Where(i => pending.Contains(i.Key)))
                    lines.TryAdd(item.Key, $"{item.Display} · 等待匹配");
                foreach (var item in latest.Items) lines.TryAdd(item.Media.Key, $"{item.Media.Label} · 本机 {item.Progress:0.##}% · 无新增操作");
            }
            bool retry = resume.Retry;
            var health = SyncHealth.Unknown;
            if (live && Live)
            {
                var delivered = new HashSet<string>();
                var delivery = await SendPendingAsync(stop, outcomes: lines, cloudAdvanced: () => retry = true,
                    watchDelivered: job => delivered.Add(job.Media.Key));
                if (delivered.Count > 0 && Live)
                    note += await RefreshRatingHistoryAsync(null, scores, stop, delivered);
                if (Live) DraftsChanged?.Invoke();
                health = delivery.Health == SyncHealth.Unknown && rounds.Count > 0
                    ? SyncHealth.Healthy : delivery.Health;
                note += $" 已上传 Trakt {delivery.Uploaded} 条。";
                if (delivery.Message is not null) note += " " + delivery.Message;
            }
            var candidates = latest is null ? null : AudiencePrefetch.Select(newDrafts, previous, latest, watched, now);
            return new(read, changes, note, health, lines.Values.ToArray(), retry, candidates);
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            return new(read, Array.Empty<Change>(), $"{read.Message} {e.Message}",
                live && Live ? ProblemFor(e) : SyncHealth.Unknown, lines.Values.ToArray());
        }
    }

    public Task CheckPersonalRatingsAsync(Kind kind, CancellationToken stop) => AccountOperationAsync(async () =>
    {
        if (Live)
            await RefreshPersonalRatingsAsync(await trakt.LastActivitiesAsync(stop), stop, kind);
        return true;
    }, stop);

    private async Task<Dictionary<string, int>> RefreshPersonalRatingsAsync(JsonElement activities,
        CancellationToken stop, Kind? requested = null)
    {
        var cached = store.GetJson<Dictionary<Kind, PersonalRatings>>("cloud_personal_ratings") ?? new();
        var refreshed = new Dictionary<Kind, PersonalRatings>(cached);
        foreach (var (kind, type) in new[] { (Kind.Movie, "movies"), (Kind.Episode, "episodes"), (Kind.Season, "seasons") })
            if (requested is null || requested == kind)
                refreshed[kind] = await trakt.PersonalRatingsAsync(activities, kind, type, cached.GetValueOrDefault(kind), stop);
        var scores = refreshed.Where(pair => requested is null || pair.Key == requested)
            .SelectMany(pair => pair.Value.Scores).ToDictionary(entry => entry.Key, entry => entry.Value);
        stop.ThrowIfCancellationRequested();
        if (Live && (requested.HasValue || refreshed.Any(pair => pair.Value != cached.GetValueOrDefault(pair.Key))))
            store.ApplyPersonalRatings(refreshed, scores);
        return scores;
    }

    private async Task<string> RefreshRatingHistoryAsync(JsonElement? activities,
        Dictionary<string, int>? scores, CancellationToken stop, IReadOnlySet<string>? delivered = null)
    {
        try
        {
            var activity = activities ?? await trakt.LastActivitiesAsync(stop);
            var movies = TraktClient.ActivityRevision(activity, "movies", "watched_at");
            var episodes = TraktClient.ActivityRevision(activity, "episodes", "watched_at");
            var previous = store.GetJson<RatingHistory>("rating_history");
            if (activities.HasValue && previous?.Matches(movies, episodes) == true) return "";
            var history = await trakt.RecentRatingHistoryAsync(DateTimeOffset.UtcNow, stop);
            // Trakt history uses a seconds-precision cutoff. A just-saved watch
            // can fall beyond it even after the activity revision has advanced.
            if (delivered is not null && delivered.Except(history.Select(h => h.Media.Key)).Any())
            {
                await Task.Delay(1100, stop);
                history = await trakt.RecentRatingHistoryAsync(DateTimeOffset.UtcNow, stop);
            }
            var items = history.ToDictionary(item => item.Media.Key);
            foreach (var item in history.Where(item => item.Media.Kind == Kind.Episode))
                if (await trakt.WatchedSeasonAsync(item.Media, stop) is { } season &&
                    (!items.TryGetValue(season.Key, out var earlier) || earlier.WatchedAt < item.WatchedAt))
                    items[season.Key] = new(season, item.WatchedAt);
            var current = new RatingHistory(movies, episodes,
                items.ToDictionary(item => item.Key, item => item.Value.WatchedAt));
            stop.ThrowIfCancellationRequested();
            if (!Live) return "";
            var added = store.ImportRatingHistory(current, previous, items.Values.Select(item => item.Media), scores);
            return added > 0 ? $" 已从 Trakt 补入 {added} 条待评分。" : "";
        }
        catch (Exception error) when (!stop.IsCancellationRequested)
        {
            return $" Trakt 待评分补录待重试：{error.Message}";
        }
    }

    private async Task<(bool Retry, string Message)> ReconcilePlaybackAsync(
        Dictionary<string, CloudPause> cloud, WatchedEpisodes watched, CatalogResult? latest, Dictionary<string, ResumeWrite> writes,
        ScanTrigger trigger, bool live, uint? input, DateTimeOffset now, Dictionary<string, string> lines,
        List<Media> newDrafts, IReadOnlyDictionary<string, int>? scores, CancellationToken stop)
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
            if (watched.Contains(media)) { Report(media.Label + " · Trakt 已看完"); continue; }
            var local = localItems?.GetValueOrDefault(media.Key);
            var receipt = writes.GetValueOrDefault(media.Key);
            if (local is null && receipt?.Saved is not null && media.ShowId is int showId &&
                localItems?.Values.FirstOrDefault(i => i.Media.ShowId == showId) is { } head &&
                watched.Contains(head.Media) && (head.Media.Season < media.Season ||
                    head.Media.Season == media.Season && head.Media.Episode < media.Episode))
                receipt = null; // The library still offers an earlier, completed episode for this show.
            var action = ResumeRules.Decide(pause, local?.Progress, receipt);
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
                Report(label + (local is null ? " · 此前已同步，本轮未读到该集或影片" : " · 已同步"));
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
                        newDrafts.AddRange(store.SaveRound(null,
                            [new(match.Media, progress, progress >= SyncRules.Threshold(match.Media, show, now))], now, scores: scores));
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
        Dictionary<string, string>? outcomes = null, Action? cloudAdvanced = null, Action<SyncJob>? watchDelivered = null,
        IReadOnlySet<string>? onlyWatches = null)
    {
        if (acquire) await gate.WaitAsync(stop);
        try
        {
            if (!Live) return new(SyncHealth.Unknown, "预览模式，记录留在本地。");
            if (!trakt.IsAuthorized) return new(SyncHealth.AuthorizationRequired, "等待 Trakt 授权。");
            var result = new DeliveryResult(SyncHealth.Unknown);
            Dictionary<string, CloudPause>? cloud = null;
            WatchedEpisodes? watched = null;
            void Record(SyncJob job, string message)
            {
                if (outcomes is not null)
                    outcomes[job.Media.Key] = outcomes.GetValueOrDefault(job.Media.Key, job.Media.Label) + " · " + message;
            }
            int uploaded = 0;
            var jobs = store.Queue();
            long nextWatch = 0;
            foreach (var job in jobs)
            {
                if (onlyWatches is not null && (job.Action != "watch" || !onlyWatches.Contains(job.Media.Key))) continue;
                if (!Live) break;
                try
                {
                    if (job.Action == "pause")
                    {
                        if (job.Media.Kind == Kind.Episode)
                        {
                            var cached = store.GetJson<WatchedEpisodes>("cloud_watched_episodes");
                            watched ??= await trakt.WatchedEpisodesAsync(cached, stop);
                            if (watched.Contains(job.Media))
                            {
                                var writes = store.GetJson<Dictionary<string, ResumeWrite>>("resume_writes") ?? new();
                                store.ApplyWatchedEpisodes(watched, watched != cached, writes);
                                Record(job, "Trakt 已看完");
                                continue;
                            }
                        }
                        cloud ??= await trakt.PlaybackAsync(stop);
                        if (cloud.TryGetValue(job.Media.Key, out var pause) && pause.Progress >= job.Value - 0.005)
                        {
                            if (pause.Progress > job.Value + 0.005) cloudAdvanced?.Invoke();
                            Record(job, $"Trakt 已有 {pause.Progress:0.##}%");
                            store.Sent(job);
                            continue;
                        }
                    }
                    if (job.Action == "watch" && nextWatch > Environment.TickCount64)
                        await Task.Delay((int)Math.Max(0, nextWatch - Environment.TickCount64), stop);
                    if (!Live) break;
                    var recordedStars = await trakt.DeliverAsync(job, stop,
                        () => Live && (job.Action != "rating" || store.IsQueuedRating(job)));
                    store.Sent(job, recordedStars);
                    if (job.Action == "watch")
                    {
                        nextWatch = Environment.TickCount64 + 1100;
                        watchDelivered?.Invoke(job);
                    }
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
        if (!Mappings.Read().Any(m => m.Item.Key == item.Key) ||
            item.Season.HasValue && season.HasValue && item.Season != season) return false;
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
