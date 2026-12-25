using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

// Only the local settings store owns snapshots and consent. Never pick the most
// recent snapshot. All three account IDs must match, even on legacy recovery.
internal sealed class WatchStorage(LocalStore store)
{
    private const string Active = "watch:active";
    private const string Suspended = "watch:suspended";
    public WatchAccounts? Profile => store.GetJson<WatchAccounts>(Active) is { } p &&
        p.Trakt == store.CurrentAccount ? p : null;
    private static string Key(WatchAccounts profile, string name) => $"watch:{profile.Key}:{name}";
    public WatchCatalog Catalog(WatchAccounts profile) =>
        store.GetJson<WatchCatalog>(Key(profile, "catalog")) ?? new();
    public WatchJournal Journal(WatchAccounts profile) =>
        store.GetJson<WatchJournal>(Key(profile, "journal")) ?? new();
    public WatchSnapshot? Snapshot(WatchAccounts profile) => store.GetJson<WatchSnapshot>(Key(profile, "snapshot"));
    public void Save(WatchAccounts profile, WatchCatalog catalog) => store.SetJson(Key(profile, "catalog"), catalog);
    public void Save(WatchAccounts profile, WatchJournal journal) => store.SetJson(Key(profile, "journal"), journal);
    public void Save(WatchSnapshot data) => store.SetJson(Key(data.Accounts, "snapshot"), data);
    public void SaveProgress(WatchSnapshot data, WatchJournal journal) =>
        store.SaveWatchProgress(Key(data.Accounts, "snapshot"), data, Key(data.Accounts, "journal"), journal);
    public bool CanRestore => Profile is null && store.HasWatchSnapshots();
    public bool WasActive(WatchAccounts profile) => store.Get(Suspended) == profile.Key;

    public void Activate(WatchAccounts profile)
    {
        store.SetJson(Active, profile);
        store.Set(Suspended, null);
    }

    // Disable all background work before credentials can be replaced. Retain
    // the prior key across failed verification, cancellation and app restarts.
    public WatchAccounts? Suspend()
    {
        var previous = Profile;
        if (previous is not null) store.Set(Suspended, previous.Key);
        store.Set(Active, null);
        return previous;
    }

    public void Detach()
    {
        store.Set(Active, null);
        store.Set(Suspended, null);
    }

    public WatchView? Load() => Profile is { } profile ? Load(profile) : null;

    public WatchView? Load(WatchAccounts profile)
    {
        if (profile.Trakt != store.CurrentAccount || Snapshot(profile) is not { } data || data.Accounts != profile) return null;
        return WatchPlanner.Build(data, Catalog(profile), Journal(profile));
    }

    public void Clear()
    {
        if (Profile is not { } profile) return;
        Detach();
        foreach (var name in new[] { "catalog", "journal", "snapshot" }) store.Set(Key(profile, name), null);
    }
}

internal sealed class WatchEngine(LocalStore store, Func<bool> live, Func<CancellationToken, IWatchSession> connect)
{
    public WatchStorage Storage { get; } = new(store);

    public async Task<WatchView?> RestoreAsync(WatchAccounts? previous, RatingSite? changed, WatchView? retained,
        CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!Storage.CanRestore) return Storage.Load();
        if (previous is not null && !Storage.WasActive(previous)) previous = null;
        using var session = connect(stop);
        var profile = await session.IdentifyAsync(previous, changed);
        stop.ThrowIfCancellationRequested();
        // An idle preview stays unchanged while the login gate is held. Reuse
        // it only after checking its owner, so the grid can retain its selection.
        var saved = previous == profile && retained?.Snapshot.Accounts == profile ? retained : Storage.Load(profile);
        stop.ThrowIfCancellationRequested();
        if (profile.Trakt != store.CurrentAccount || Storage.Profile is not null)
            throw new WatchFailure("账号已变化，请重新核对。");
        if (saved is null)
        {
            Storage.Detach();
            return null;
        }
        // An older version may have lost the active key, or this may be a
        // switch to a previously used account. Keep its queue for review but
        // require explicit consent before resuming scheduled writes.
        if (!Storage.WasActive(profile) && saved.Journal.Options.Automatic && !saved.Journal.Paused)
        {
            saved.Journal.Paused = true;
            Storage.Save(profile, saved.Journal);
        }
        Storage.Activate(profile);
        return saved;
    }

    internal static HashSet<string> Signals(WatchSnapshot data)
    {
        var keys = data.Trakt.Keys.Select(k => "T:" + k).ToHashSet();
        foreach (var key in data.Ratings.Keys) keys.Add("RT:" + key);
        foreach (var item in data.Imdb.Values)
        {
            keys.Add("I:" + item.Id);
            if (item.Rating.HasValue) keys.Add("RI:" + item.Id);
        }
        foreach (var item in data.Douban.Values)
        {
            keys.Add("D:" + item.Id);
            if (item.Rating.HasValue) keys.Add("RD:" + item.Id);
        }
        return keys;
    }

    private static string Signal(WatchOperation task) =>
        (task.Site switch { RatingSite.Imdb => "I:", RatingSite.Douban => "D:", _ => "T:" }) + task.Id;

    private static void ReconcileQueue(WatchView view)
    {
        var j = view.Journal;
        var valid = view.Rows.Where(r => r.Pending).SelectMany(row => row.Tasks).Select(op => op.Key).ToHashSet();
        foreach (var (key, remainder) in j.AfterWatch.ToArray())
        {
            if (valid.Contains(key) && j.Approved.Contains(key)) continue;
            if (j.Approved.Contains(key) && valid.Contains(remainder))
            {
                j.Approved.Add(remainder);
                if (j.Errors.TryGetValue(key, out var error)) j.Errors[remainder] = error;
            }
            j.AfterWatch.Remove(key);
        }
        j.Approved.IntersectWith(valid);
        foreach (var key in j.Errors.Keys.Where(k => !valid.Contains(k)).ToArray()) j.Errors.Remove(key);
    }

    internal static WatchOperation[] Select(WatchView view, HashSet<string>? requested, bool automatic)
    {
        var j = view.Journal;
        var current = Signals(view.Snapshot);
        var tasks = new List<WatchOperation>();
        if (automatic)
        {
            if (j.Paused || !j.Options.Automatic) return [];
            j.Removed.UnionWith(j.PriorSignals.Except(current));
        }
        foreach (var row in view.Rows.Where(row => row.Pending))
        {
            bool newWatch = row.Signals.Any(s => !s.StartsWith("R", StringComparison.Ordinal) && !j.PriorSignals.Contains(s));
            bool newRating = row.Signals.Any(s => s.StartsWith("R", StringComparison.Ordinal) && !j.PriorSignals.Contains(s));
            foreach (var task in row.Tasks)
            {
                var key = Signal(task);
                bool userApproved = requested?.Contains(task.Key) == true;
                if (automatic)
                {
                    // Never recreate a manual removal or import an old backlog as
                    // a side effect of a new rating/newly discovered mapping.
                    if (j.Removed.Contains(key) || task.Rating.HasValue && j.Removed.Contains("R" + key)) continue;
                    if (task.ManualReview && !j.Approved.Contains(task.Key)) continue;
                    if (!j.Approved.Contains(task.Key) && !(task.AddWatch ? newWatch : newRating || newWatch)) continue;
                }
                else if (!userApproved) continue;
                tasks.Add(task);
            }
        }
        j.Approved.UnionWith(tasks.Select(task => task.Key));
        if (automatic) j.PriorSignals = current;
        return tasks.DistinctBy(task => task.Target).ToArray();
    }

    public WatchView Update(WatchView view, Action<WatchJournal, WatchCatalog> change)
    {
        var profile = view.Snapshot.Accounts;
        if (Storage.Profile != profile) throw new WatchFailure("账号已切换，请重新扫描。");
        var j = view.Journal;
        change(j, view.Catalog);
        var rebuilt = WatchPlanner.Build(view.Snapshot, view.Catalog, j);
        ReconcileQueue(rebuilt);
        Storage.Save(profile, j);
        Storage.Save(profile, view.Catalog);
        return rebuilt;
    }

    public WatchView Configure(WatchView view, WatchOptions options)
    {
        if (options.Minutes is < 1 or > 10080) throw new WatchFailure("间隔须为 1 至 10080 分钟。");
        return Update(view, (j, _) =>
        {
            if (options.Automatic && (!j.Options.Automatic || options.Ratings != j.Options.Ratings))
                j.PriorSignals = Signals(view.Snapshot);
            j.Paused = false;
            j.NextRun = options.Automatic ? DateTimeOffset.UtcNow.AddMinutes(options.Minutes) : null;
            if (options.Private != j.Options.Private || options.Ratings != j.Options.Ratings) j.Approved.Clear();
            j.Options = options;
        });
    }

    public async Task<WatchMapping> ValidateAsync(WatchView view, WatchRow row,
        WatchMappingInput input, CancellationToken stop)
    {
        using var session = connect(stop);
        session.Bind(view.Snapshot.Accounts);
        var resolver = new WatchResolver(session, view.Snapshot, view.Catalog, WatchIndex.Instance);
        return await resolver.MatchAsync(row, input);
    }

    public WatchView Confirm(WatchView view, WatchMapping mapping) => Update(view, (j, catalog) =>
    {
        var m = mapping.Link.Media;
        if (mapping.Show is { } show) catalog.Shows[show.Id] = show;
        if (mapping.Detail is { } detail) catalog.Details[detail.Id] = detail;
        catalog.Confirmed[m.Key] = mapping.Link;
        j.Log(m.Label, "已确认平台匹配");
    });

    // Refresh only missing episode IDs. The existing account snapshot, original
    // observation time, auto-sync baseline and all remote watches stay intact.
    public async Task<WatchView> ResolveEpisodesAsync(Action<string> progress, CancellationToken stop, bool repairOnly = false)
    {
        if (Storage.Load() is not { } old) throw new WatchFailure("请先扫描三端历史。");
        var profile = old.Snapshot.Accounts;
        using var session = connect(stop);
        session.Bind(profile);
        var requests = WatchEpisodeRepair.Requests(old);
        if (requests.Length > 0)
        {
            progress("正在核对 IMDb 账号和失效的单集编号…");
            await session.VerifyTargetAsync(RatingSite.Imdb);
            var repairs = new Dictionary<string, EpisodeMatch>();
            foreach (var group in requests.GroupBy(r => r.Series))
            {
                stop.ThrowIfCancellationRequested();
                var directory = await session.EpisodesAsync(group.Key);
                foreach (var (task, series) in group)
                {
                    // If an entire set of independently watched episode IDs
                    // contradicts the show's parent, a date alone is unsafe.
                    var proposal = WatchEditionRepair.RequiresEditionCheck(old, task, series, directory)
                        ? await WatchEditionRepair.ResolveAsync(old, task, series, directory, session)
                        : WatchEpisodeRepair.Resolve(old, task, series, directory);
                    if (proposal is not null) repairs.Add(task.Media.Key, proposal);
                }
            }
            stop.ThrowIfCancellationRequested();
            if (Storage.Profile != profile) throw new WatchFailure("账号已变更，请恢复原账号。");
            // Keep all unrelated episode links untouched. A replacement gets
            // a new key and requires fresh confirmation before any write.
            foreach (var (key, link) in repairs) old.Catalog.Repairs[key] = link;
            old.Journal.Log("核对失效编号", $"核对 {requests.Length} 集，找到 {repairs.Count} 个候选，未写入平台");
            Storage.Save(profile, old.Catalog);
        }
        if (repairOnly)
        {
            var result = WatchPlanner.Build(old.Snapshot, old.Catalog, old.Journal);
            ReconcileQueue(result);
            Storage.Save(profile, old.Journal);
            return result;
        }
        var resolver = new WatchResolver(session, old.Snapshot, old.Catalog, WatchIndex.Instance);
        try
        {
            await resolver.EnrichEpisodesAsync(message =>
            {
                stop.ThrowIfCancellationRequested();
                progress(message);
            });
            stop.ThrowIfCancellationRequested();
            if (Storage.Profile != profile) throw new WatchFailure("账号已变更，请重新扫描。");
            if (resolver.Warning is string warning) throw new WatchFailure(warning);
            var view = WatchPlanner.Build(old.Snapshot, old.Catalog, old.Journal);
            ReconcileQueue(view);
            old.Journal.Log("核对单集", $"需确认 {view.Rows.Count(r => r.Review)} 行，未写入平台");
            Storage.Save(profile, old.Journal);
            return view;
        }
        finally { Storage.Save(profile, old.Catalog); }
    }

    public async Task<WatchView> RunAsync(bool automatic, HashSet<string>? requested, bool resolve,
        Action<string> progress, CancellationToken stop, Action<WatchView>? preview = null)
    {
        if (requested is not null)
        {
            if (automatic) throw new WatchFailure("自动同步不能附带手动选择。");
            return await RunLocalAsync(requested, progress, stop, preview);
        }
        var active = Storage.Profile;
        var writing = automatic;
        var oldJournal = active is null ? new WatchJournal() : Storage.Journal(active);
        if (writing && (active is null || !live())) throw new WatchFailure("请先完成扫描并启用实际同步。");
        if (automatic && (!oldJournal.Options.Automatic || oldJournal.Paused))
            throw new WatchFailure("跨平台自动同步已暂停。");
        var prior = active is null ? null : Storage.Snapshot(active);
        var quick = automatic && prior is not null && prior.FullAt > DateTimeOffset.UtcNow.AddDays(-1);
        using var session = connect(stop);
        // Scores are part of every read-only comparison. Publishing them is a
        // separate opt-in, so enabling it never treats existing votes as new.
        var data = await session.ScanAsync(quick ? prior : null, true);
        var profile = data.Accounts;
        if (profile.Trakt != store.CurrentAccount || writing && (active != profile || Storage.Profile != active))
        {
            Storage.Detach();
            throw new WatchFailure("三端账号组合已变化，未写入。请重新扫描并确认。");
        }
        var j = active == profile ? oldJournal : Storage.Journal(profile);
        if (active != profile && !Storage.WasActive(profile))
        {
            j.Options = j.Options with { Automatic = false };
            j.NextRun = null;
            j.Paused = false;
            j.Approved.Clear();
            j.AfterWatch.Clear();
        }
        stop.ThrowIfCancellationRequested();
        var catalog = Storage.Catalog(profile);
        var resolver = new WatchResolver(session, data, catalog, WatchIndex.Instance);
        resolver.ReuseDrafts(store);
        Storage.Save(data);
        Storage.Save(profile, j);
        Storage.Activate(profile);
        long nextView = 0;
        void Checkpoint()
        {
            Storage.Save(profile, catalog);
            if (preview is null || Environment.TickCount64 < nextView) return;
            nextView = Environment.TickCount64 + 60000;
            // Give the dispatcher an independent copy while this worker continues.
            if (Storage.Load() is { } partial) preview(partial);
        }
        try
        {
            if (resolve)
            {
                Checkpoint();
                await resolver.EnrichAsync(progress, Checkpoint, stop);
                j.CatalogWarning = resolver.Warning;
                if (j.CatalogWarning is { } warning)
                {
                    j.Log("匹配未全部完成", warning, true);
                }
            }
            stop.ThrowIfCancellationRequested();
            var view = WatchPlanner.Build(data, catalog, j);
            ReconcileQueue(view);
            if (j.Errors.Count > 0) view = WatchPlanner.Build(data, catalog, j);
            if (!writing)
            {
                j.Log("全量预览", $"共 {view.Rows.Length} 行，待同步 {view.Rows.Count(r => r.Pending)} 行");
                return view;
            }
            var priorSignals = j.PriorSignals;
            var tasks = Select(view, null, true);
            // History reads must be complete on all sites. A failure confined
            // to optional metadata should hold only that site's deliveries.
            // Keep the earlier baseline so unresolved new watches get another
            // chance, while successful receipts cannot be reimported.
            if (automatic && resolver.Warning is not null) j.PriorSignals = priorSignals;
            await DeliverAsync(session, view, tasks, resolver.InterruptedSites.ToHashSet(), progress, stop, false, preview);
            return WatchPlanner.Build(data, catalog, j);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            if (writing) j.Paused = true;
            j.Log("已暂停", "保留已核对的记录和匹配，下次先重新扫描");
            throw;
        }
        finally
        {
            Storage.Save(profile, catalog);
            if (j.Options.Automatic) j.NextRun = DateTimeOffset.UtcNow.AddMinutes(j.Options.Minutes);
            Storage.SaveProgress(data, j);
        }
    }

    private async Task<WatchView> RunLocalAsync(HashSet<string> requested, Action<string> progress,
        CancellationToken stop, Action<WatchView>? preview)
    {
        if (!live() || Storage.Load() is not { } view) throw new WatchFailure("请先完成扫描并启用实际同步。");
        var j = view.Journal;
        var data = view.Snapshot;
        ReconcileQueue(view);
        var tasks = Select(view, requested, false);
        if (!j.Options.Automatic) j.Paused = false;
        if (tasks.Length != requested.Count) j.Log("本地复查", "跳过已完成或匹配发生变化的操作");
        try
        {
            if (tasks.Length > 0)
            {
                using var session = connect(stop);
                session.Bind(data.Accounts);
                await DeliverAsync(session, view, tasks, [], progress, stop, true, preview);
            }
            var result = WatchPlanner.Build(data, view.Catalog, j);
            ReconcileQueue(result);
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            j.Paused = true;
            j.Log("已暂停", "已保留进度，可从本地继续未完成的操作");
            throw;
        }
        finally { Storage.SaveProgress(data, j); }
    }

    private async Task DeliverAsync(IWatchSession session, WatchView view, WatchOperation[] tasks,
        HashSet<RatingSite> blocked, Action<string> progress, CancellationToken stop, bool local,
        Action<WatchView>? preview)
    {
        var j = view.Journal;
        var data = view.Snapshot;
        var verified = new HashSet<RatingSite>();
        foreach (var site in tasks.Select(t => t.Site).Distinct())
            j.Interruptions.Remove(site.ToString().ToLowerInvariant());
        foreach (var task in tasks)
            if (task.RatingOnlyKey is { } remainder) j.AfterWatch[task.Key] = remainder;
        // Persist all consent before the first network call. Uncommitted work
        // can safely replay because each provider checks its target first.
        Storage.Save(data.Accounts, j);
        int pendingReceipts = 0;
        int batchFrom = local ? 0 : int.MaxValue;
        long nextPreview = Environment.TickCount64 + 60000;
        for (int n = 0; n < tasks.Length; n++)
        {
            var task = tasks[n];
            stop.ThrowIfCancellationRequested();
            if (blocked.Contains(task.Site))
            {
                j.Errors[task.Key] = task.Site.Name() + " 已暂停访问，保留任务稍后重试。";
                continue;
            }
            if (!live() || Storage.Profile != data.Accounts) throw new WatchFailure("账号或同步模式已变更，已停止写入。");
            progress($"正在核对并同步 {n + 1} / {tasks.Length} · {task.Action}");
            try
            {
                if (local && !verified.Contains(task.Site))
                {
                    await session.VerifyTargetAsync(task.Site);
                    verified.Add(task.Site);
                    stop.ThrowIfCancellationRequested();
                    if (!live() || Storage.Profile != data.Accounts) throw new WatchFailure("账号或同步模式已变更，已停止写入。");
                }
                int count = n >= batchFrom ? tasks.Skip(n).Take(10).TakeWhile(t =>
                    t is { Site: RatingSite.Imdb, AddWatch: true, Rating: null }).Count() : 0;
                WatchReceipt[]? receipts = null;
                if (count > 1)
                {
                    try
                    {
                        receipts = await session.WriteWatchesAsync(tasks[n..(n + count)]);
                        if (receipts.Length != count || receipts.Where((r, i) =>
                            r is not { Watched: true } || r.Id != tasks[n + i].Id).Any())
                            throw new WatchFailure("IMDb 批量回读不完整。", code: "batch");
                    }
                    catch (WatchFailure ex) when (ex.Code is "batch" or "batch_item")
                    {
                        // One stale title ID should only slow its own group.
                        batchFrom = ex.Code == "batch_item" ? n + count : int.MaxValue;
                        receipts = null;
                        progress(ex.Code == "batch_item" ? "IMDb 本组有条目未确认，仅本组逐项核对。" :
                            "IMDb 批量结果未确认，改为逐项核对。");
                    }
                }
                if (receipts is null)
                {
                    var receipt = await session.WriteAsync(task);
                    if (receipt.Id != task.Id || !receipt.Watched || task.Rating.HasValue && receipt.Rating is null)
                        throw new WatchFailure("尚未回读到目标记录。", false);
                    receipts = [receipt];
                }
                for (int i = 0; i < receipts.Length; ++i)
                {
                    var done = tasks[n + i];
                    var receipt = receipts[i];
                    ApplyReceipt(data, done, receipt);
                    j.Approved.Remove(done.Key);
                    j.AfterWatch.Remove(done.Key);
                    j.Errors.Remove(done.Key);
                    j.PriorSignals.Add(Signal(done));
                    if (receipt.Rating.HasValue) j.PriorSignals.Add("R" + Signal(done));
                    j.Log(done.Media.Label, done.Rating.HasValue && receipt.Rating != done.Rating ?
                        done.Site.Name() + " 已看，保留已有评分" : done.Action);
                }
                pendingReceipts += receipts.Length;
                n += receipts.Length - 1;
            }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                if (local && !verified.Contains(task.Site) ||
                    e is WatchFailure { Halt: true } or HttpRequestException or OperationCanceledException)
                {
                    blocked.Add(task.Site);
                    j.Interruptions[task.Site.ToString().ToLowerInvariant()] = e is WatchFailure f ? f.Code : "other";
                }
                var message = ErrorText(e);
                j.Errors[task.Key] = message;
                j.Log(task.Media.Label, task.Action + " · " + message, true);
                if (e is WatchFailure { Code: "account" })
                {
                    j.Paused = true;
                    Storage.Detach();
                    throw;
                }
            }
            if (pendingReceipts >= 20 || blocked.Contains(task.Site))
            {
                Storage.SaveProgress(data, j);
                pendingReceipts = 0;
                if (preview is not null && Environment.TickCount64 >= nextPreview)
                {
                    nextPreview = Environment.TickCount64 + 60000;
                    if (Storage.Load() is { } partial) preview(partial);
                }
            }
        }
    }

    private static void ApplyReceipt(WatchSnapshot data, WatchOperation job, WatchReceipt receipt)
    {
        var m = job.Media;
        if (job.Site == RatingSite.Trakt)
        {
            if (job.AddWatch) data.Trakt.TryAdd(m.Key, new(m, job.At, job.Link?.Series));
            if (receipt.Rating is int rating) data.Ratings[m.Key] = rating;
            return;
        }
        var list = job.Site == RatingSite.Imdb ? data.Imdb : data.Douban;
        if (list.TryGetValue(job.Id, out var item))
            list[job.Id] = item with { Rating = receipt.Rating ?? item.Rating };
        else list[job.Id] = new(job.Id, m.Label, job.Site == RatingSite.Douban ? "entry" :
            m.Kind == Kind.Movie ? "movie" : "episode", true, Rating: receipt.Rating,
            Parent: job.Link?.Series, Season: job.Link?.Title.Season, Episode: job.Link?.Title.Episode);
    }

    public static string ErrorText(Exception ex) => ex switch
    {
        WatchFailure failure => failure.Message,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "Trakt 访问频率受限，请稍后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "请检查 Trakt 授权。",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Trakt 未找到指定条目。",
        HttpRequestException { StatusCode: { } code } => $"Trakt 请求失败（HTTP {(int)code}），请稍后重试。",
        HttpRequestException e => TraktHttpHandler.ConnectionProblem(e) ?? "Trakt 连接失败，请检查网络后重新扫描。",
        InvalidDataException e when e.Message.StartsWith("Trakt ", StringComparison.Ordinal) &&
            !e.Message.Contains('/') && e.Message.Length < 65 => e.Message,
        InvalidDataException => "Trakt 返回的记录或分页不完整，已停止。请重新扫描。",
        OperationCanceledException => "连接超时，请稍后重试。",
        _ => "操作未完成，请检查连接后重新扫描。"
    };
}
