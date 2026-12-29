using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Windows.AppNotifications.Builder;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private readonly WatchController watch;
    private DispatcherTimer? watchTimer;
    private WatchWindow? watchWindow;

    private void ShowWatchWindow()
    {
        if (watchWindow is null)
        {
            watchWindow = new WatchWindow(watch, () => ShowPanel(true));
            watchWindow.Closed += (_, _) => watchWindow = null;
            if (trakt.IsAuthorized && !authorizing && mcpSignIns.Count == 0) watch.Restore();
        }
        if (watchWindow.WindowState == WindowState.Minimized) watchWindow.WindowState = WindowState.Normal;
        watchWindow.Show();
        watchWindow.Activate();
    }

    private void StartWatchTimer()
    {
        watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        watchTimer.Tick += (_, _) =>
        {
            if (!stopping && !agentExiting && !updating && !authorizing && mcpSignIns.Count == 0) watch.CheckDue();
        };
        watchTimer.Start();
        watch.Attention += reason =>
        {
            if (stopping || watchWindow?.IsVisible == true) return;
            var notification = new AppNotificationBuilder().AddArgument("action", "watch")
                .AddText("跨平台同步").AddText(reason).BuildNotification();
            notification.Tag = "watch";
            notification.Group = "cross";
            TryShowNotification(notification);
        };
    }
}

// UI, tray timers and MCP share this coordinator on the dispatcher. Network
// operations run off the UI thread with a separate view of the persisted data.
internal sealed class WatchController
{
    private readonly WatchEngine engine;
    private readonly TraktClient trakt;
    private readonly Func<RatingSite, SemaphoreSlim> gate;
    private readonly Func<bool> live;
    private readonly CancellationToken exit;
    private readonly Action<Action> dispatch;
    private CancellationTokenSource? work;
    private Task running = Task.CompletedTask;
    private WatchView? view;
    private bool loaded;
    private bool noMatch;
    private bool localRun;
    private DateTimeOffset retryAfter;
    private string? lastAttention;

    public WatchController(LocalStore store, SyncRunner runner, TraktClient trakt, Func<RatingSite, SemaphoreSlim> gate,
        CancellationToken exit, Func<CancellationToken, IWatchSession>? connect = null)
    {
        this.exit = exit;
        this.trakt = trakt;
        this.gate = gate;
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatch = action => dispatcher.BeginInvoke(action);
        live = () => runner.Live;
        engine = new(store, live, connect ?? (token => new WatchSession(store, runner, trakt, gate, Report, token)));
    }

    public bool SigningIn { get; private set; }
    public bool Restoring { get; private set; }
    public bool Busy => work is not null || SigningIn;
    public bool CanRestore => !Busy && !noMatch && engine.Storage.CanRestore;
    public bool Writing { get; private set; }
    public bool Live => live();
    public string Message { get; private set; } = "";
    public string? Error { get; private set; }
    public event Action? Changed;
    public event Action? Progress;
    public event Action<string>? Attention;

    public WatchView? View
    {
        get
        {
            if (SigningIn || Restoring) return null;
            if (!loaded || view is not null && engine.Storage.Profile != view.Snapshot.Accounts)
            {
                view = engine.Storage.Load();
                loaded = true;
            }
            return view;
        }
    }

    public Task WaitAsync() => running;
    public void Cancel() => work?.Cancel();
    public void ModeChanged() { if (!Live && Writing) Cancel(); Changed?.Invoke(); }

    public async Task DetachAsync()
    {
        Cancel();
        await WaitAsync();
        engine.Storage.Detach();
        view = null;
        noMatch = false;
        Error = null;
        Message = "已断开授权。本地记录已保留，重新登录后可恢复预览。";
        Changed?.Invoke();
    }

    public async Task SignInAsync(RatingSite site, Func<Task> login)
    {
        if (SigningIn || exit.IsCancellationRequested) return;
        var retained = !Busy && loaded ? view : null;
        SigningIn = true;
        try
        {
            Cancel();
            await WaitAsync();
            if (exit.IsCancellationRequested) return;
            var previous = engine.Storage.Suspend();
            view = null;
            loaded = true;
            Error = null;
            Message = $"正在登录{site.Name()}，本地记录已保留。";
            Changed?.Invoke();
            try { await login(); }
            finally
            {
                // A canceled login can still leave the original session valid.
                // The login callback releases the service gate before we verify it.
                if (!exit.IsCancellationRequested && engine.Storage.CanRestore)
                {
                    running = RestoreAsync(previous, site, retained);
                    await running;
                }
                else Message = "";
            }
        }
        finally
        {
            SigningIn = false;
            Changed?.Invoke();
        }
    }

    public void Restore()
    {
        if (CanRestore && !exit.IsCancellationRequested) running = RestoreAsync(null, null, null);
    }

    private async Task RestoreAsync(WatchAccounts? previous, RatingSite? changed, WatchView? retained)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(exit);
        work = active;
        Restoring = true;
        noMatch = false;
        Message = "正在核对账号并恢复本地预览…";
        Error = null;
        Changed?.Invoke();
        try
        {
            view = await Task.Run(() => engine.RestoreAsync(previous, changed, retained, active.Token));
            loaded = true;
            noMatch = view is null;
            Message = view is null ? "当前账号组合没有保存的预览。原账号的记录已保留。" :
                $"已恢复上次预览，共 {view.Rows.Length:N0} 行。未重新扫描或写入平台。";
            if (view?.Journal is { Paused: true, Options.Automatic: true })
                Message += " 自动同步已暂停，请在同步设置中确认。";
            if (view?.Journal.CatalogWarning is { } warning) Message += " 上次扫描时，" + warning;
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested)
        {
            loaded = false;
            Message = "已停止核对。本地记录已保留，可稍后恢复预览。";
        }
        catch (Exception ex)
        {
            loaded = false;
            Error = WatchEngine.ErrorText(ex);
            Message = Error + " 预览仍保存在本机，可稍后重试恢复。";
        }
        finally
        {
            Restoring = false;
            work = null;
            if (!SigningIn) Changed?.Invoke();
        }
    }

    private void Report(string message)
    {
        var origin = work;
        dispatch(() =>
        {
            if (origin is null || work != origin) return;
            Message = message;
            Progress?.Invoke();
        });
    }

    public void CheckDue(bool early = false)
    {
        if (exit.IsCancellationRequested || Busy || !Live || DateTimeOffset.UtcNow < retryAfter ||
            engine.Storage.Profile is not { } profile) return;
        var journal = engine.Storage.Journal(profile);
        if (journal.Paused || !journal.Options.Automatic || !early && journal.NextRun > DateTimeOffset.UtcNow) return;
        Start(automatic: true);
    }

    public void Start(bool automatic = false, HashSet<string>? requested = null, bool resolve = true, bool episodesOnly = false,
        bool repairOnly = false)
    {
        if (Busy || exit.IsCancellationRequested) return;
        running = RunAsync(automatic, requested, resolve, episodesOnly || repairOnly, repairOnly);
    }

    private async Task RunAsync(bool automatic, HashSet<string>? requested, bool resolve, bool episodesOnly, bool repairOnly)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(exit);
        work = active;
        noMatch = false;
        localRun = requested is not null || repairOnly;
        Writing = automatic || requested is not null;
        Message = episodesOnly ? "正在用已有预览核对 IMDb 单集目录…" :
            requested is not null ? "正在从本地队列核对目标账号…" : "开始读取观看记录…";
        Error = null;
        Changed?.Invoke();
        try
        {
            var previous = View;
            void Preview(WatchView partial) => dispatch(() =>
            {
                if (work != active || active.IsCancellationRequested) return;
                view = partial;
                loaded = true;
                Changed?.Invoke();
            });
            var result = await Task.Run(() => episodesOnly ? engine.ResolveEpisodesAsync(Report, active.Token, repairOnly) :
                engine.RunAsync(automatic, requested, resolve, Report, active.Token, Preview));
            var failures = result.Rows.Count(r => Matches(r, "failed"));
            var deferred = result.Rows.Count(r => Matches(r, "deferred"));
            var matches = result.Rows.Count(r => r.NeedsMatch && !r.Excluded);
            Message = Writing ? $"本轮结束，仍有 {result.Rows.Count(r => r.Pending)} 行待同步，{failures} 行失败，{deferred} 行待重试。" :
                episodesOnly ? $"单集目录核对完成，{result.Rows.Count(r => r.Review)} 行需确认。未写入平台。" :
                $"预览完成，{matches} 行待匹配。未向平台写入。";
            if (!localRun && result.Journal.CatalogWarning is string warning)
                Message += (episodesOnly || !resolve ? " 上次全量扫描时，" : " ") + warning;
            view = result;
            loaded = true;
            if (automatic)
            {
                if (failures > 0) Notify($"{failures} 行操作未完成，点此查看并重试。");
                else if (result.Journal.CatalogWarning is { } issue) Notify(issue);
                else if (matches > (previous?.Rows.Count(r => r.NeedsMatch && !r.Excluded) ?? 0))
                    Notify("发现需要确认的条目，请打开待匹配列表。");
                else lastAttention = null;
            }
        }
        catch (OperationCanceledException) when (active.IsCancellationRequested)
        {
            loaded = false;
            Message = "已暂停，已完成的操作和匹配已保留。";
            if (Writing && engine.Storage.Profile is { } profile)
            {
                var journal = engine.Storage.Journal(profile);
                journal.Paused = true;
                engine.Storage.Save(profile, journal);
            }
        }
        catch (Exception ex)
        {
            loaded = false;
            Message = Error = WatchEngine.ErrorText(ex);
            if (automatic)
            {
                retryAfter = DateTimeOffset.UtcNow.AddMinutes(15);
                Notify(Message);
            }
        }
        finally
        {
            Writing = false;
            work = null;
            Changed?.Invoke();
        }
    }

    private void Notify(string reason)
    {
        if (reason != lastAttention) Attention?.Invoke(reason);
        lastAttention = reason;
    }

    public void Configure(WatchOptions options)
    {
        if (Busy || View is not { } data) return;
        view = engine.Configure(data, options);
        Changed?.Invoke();
    }

    public void Exclude(WatchRow[] selection, bool excluded)
    {
        if (Busy || View is not { } data) return;
        view = engine.Update(data, (j, _) =>
        {
            var keys = selection.SelectMany(row => row.Identities());
            if (excluded) j.Excluded.UnionWith(keys);
            else j.Excluded.ExceptWith(keys);
        });
        Changed?.Invoke();
    }

    public bool SetMatchDeleted(WatchView expected, WatchRow[] selection, bool deleted)
    {
        if (Busy || View != expected || selection.Length == 0 ||
            selection.Any(row => !Matches(row, deleted ? "match" : "deleted"))) return false;
        // Dismissing an unresolved destination must not revoke approved operations
        // for the other destinations or exclude related episodes.
        view = engine.Update(expected, (journal, _) =>
        {
            foreach (var row in selection)
                if (deleted) journal.DeletedMatches.Add(row.Key);
                else journal.DeletedMatches.Remove(row.Key);
        });
        Changed?.Invoke();
        return true;
    }

    public async Task<MatchChoice[]> SearchAsync(WatchView expected, WatchSuggestions suggestions,
        string query, CancellationToken stop, int? show = null)
    {
        if (expected != View) throw new WatchFailure("预览已变化，请重新匹配。");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, exit);
        var token = lifetime.Token;
        var site = suggestions.Site;
        MatchChoice[] result;
        if (site == RatingSite.Trakt)
            result = show.HasValue ? await trakt.MatchSeasonsAsync(suggestions.Source, show.Value, query, token)
                : await trakt.MatchTitlesAsync(suggestions.Source, query, token);
        else
        {
            var mutex = gate(site);
            await mutex.WaitAsync(token);
            try
            {
                await using var process = await McpProcess.OpenAsync(site, token);
                result = await new McpRatings(site, process.Client).MatchChoicesAsync(query, suggestions.Source.Kind, token);
            }
            finally { mutex.Release(); }
        }
        token.ThrowIfCancellationRequested();
        if (expected != View) throw new WatchFailure("预览已变化，请重新匹配。");
        return result;
    }

    public async Task<WatchMapping> ValidateAsync(WatchRow row, WatchMappingInput input)
    {
        if (Busy || View is not { } data) throw new WatchFailure("请等待当前操作完成。");
        using var active = CancellationTokenSource.CreateLinkedTokenSource(exit);
        work = active;
        Changed?.Invoke();
        try
        {
            var validation = Task.Run(() => engine.ValidateAsync(data, row, input, active.Token));
            running = validation.ContinueWith(_ => { }, TaskScheduler.Default);
            return await validation;
        }
        finally { work = null; Changed?.Invoke(); }
    }

    public void Confirm(WatchView expected, WatchMapping match)
    {
        if (Busy || expected != View) throw new WatchFailure("预览已变化，请重新匹配。");
        view = engine.Confirm(expected, match);
        Changed?.Invoke();
    }

    public void Forget(WatchRow row)
    {
        if (Busy || View is not { } data) return;
        view = engine.Update(data, (_, catalog) =>
        {
            catalog.Confirmed.Remove(row.Key);
            catalog.IgnoredDrafts.Add(row.Key);
        });
        Changed?.Invoke();
    }

    public void ConfirmCandidates(WatchView expected, WatchCandidate[] candidates)
    {
        if (Busy || expected != View) throw new WatchFailure("预览已变化，请重新核对匹配。");
        view = engine.Update(expected, (j, catalog) =>
        {
            foreach (var candidate in candidates)
            {
                catalog.Confirmed[candidate.Link.Media.Key] = candidate.Link;
                j.Log(candidate.Link.Media.Label, "已确认季度匹配 · " + candidate.Evidence);
            }
        });
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (Busy) return;
        engine.Storage.Clear();
        view = null;
        noMatch = true;
        Error = null;
        Message = "已清除当前三个账号的跨平台缓存。";
        Changed?.Invoke();
    }

    public static bool Matches(WatchRow row, string? filter) => filter switch
    {
        "pending" => row.Pending, "review" => row.Review, "match" => row.NeedsMatch && !row.Excluded,
        "deleted" => row.MatchDeleted,
        "failed" => row.Failed && !row.Excluded, "deferred" => row.Deferred && !row.Excluded, "excluded" => row.Excluded,
        "done" => row.Done, _ => !row.MatchDeleted || row.Pending || row.Excluded
    };

    public object Status()
    {
        var v = View;
        var rows = v?.Rows ?? [];
        return new
        {
            busy = Busy, writing = Writing, restoring = Restoring, canRestore = CanRestore,
            message = Message, error = Error, scanned = v?.Snapshot.At,
            warning = localRun ? null : v?.Journal.CatalogWarning, scanWarning = v?.Journal.CatalogWarning,
            interruptions = v?.Journal.Interruptions,
            fullScan = v?.Snapshot.FullAt, automatic = v?.Journal.Options.Automatic ?? false,
            paused = v?.Journal.Paused ?? false, next = v?.Journal.NextRun, ratings = v?.Journal.Options.Ratings ?? false,
            total = rows.Count(r => Matches(r, "all")), trakt = v?.Snapshot.Trakt.Count, imdb = v?.Snapshot.Imdb.Count, douban = v?.Snapshot.Douban.Count,
            pending = rows.Count(r => r.Pending), operations = rows.Where(r => r.Pending).Sum(r => r.Tasks.Count),
            done = rows.Count(r => r.Done), review = rows.Count(r => r.Review), unmatched = rows.Count(r => Matches(r, "match")),
            failed = rows.Count(r => Matches(r, "failed")), deferred = rows.Count(r => Matches(r, "deferred")),
            excluded = rows.Count(r => r.Excluded), deleted = rows.Count(r => r.MatchDeleted),
            queued = v?.Journal.Approved.Count ?? 0
        };
    }

    public static bool InScope(WatchRow row, string? source, string? kind)
    {
        var type = row.Media?.Kind switch
        {
            Kind.Movie => "movie", Kind.Season => "season", Kind.Episode => "episode", _ => "unknown"
        };
        if (kind is not (null or "all") && kind != type) return false;
        return source switch
        {
            "douban" => row.Douban || row.Signals.Any(s => s.StartsWith("D:", StringComparison.Ordinal)),
            "imdb" => row.Imdb || row.Signals.Any(s => s.StartsWith("I:", StringComparison.Ordinal)),
            "trakt" => row.Trakt, _ => true
        };
    }

    public IEnumerable<object> Items(string? filter, string? source = null, string? kind = null)
    {
        if (View is not { } current) return [];
        return current.Rows.Where(row => Matches(row, filter) && InScope(row, source, kind)).Select(row => new
        {
            row.Key, row.Title, row.Trakt, row.Imdb, row.Douban, row.At, row.TraktRating, row.ImdbRating, row.DoubanRating,
            row.Pending, row.Review, row.Excluded, row.MatchDeleted, row.Issue, row.Failure, row.Deferred, row.Scope, row.ImdbId, row.DoubanId,
            targets = row.Excluded ? [] : row.Tasks.Select(t => new { site = t.Site.Name(), t.Id, t.AddWatch,
                t.Rating, t.ManualReview, queued = current.Journal.Approved.Contains(t.Key),
                failure = current.Journal.Errors.GetValueOrDefault(t.Key) }).ToArray(),
            actions = row.Excluded ? [] : row.Tasks.Select(job => job.Action).ToArray()
        });
    }
}
