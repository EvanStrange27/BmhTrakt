using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using BmhTrakt.Agent;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private string? agentAction;
    private bool agentExiting;
    private bool updating;
    private int? downloadPercent;
    private static string RunningVersion => typeof(TrayApp).Assembly.GetName().Version!.ToString(3);
    private bool CannotExit => runner.IsBusy || watch.Busy || checking || authorizing || mcpSignIns.Count != 0 ||
        imdbMcpGate.CurrentCount == 0 || doubanMcpGate.CurrentCount == 0 || Windows.OfType<Window>().Any(w => w.IsVisible);

    private void StartAgentServer()
    {
        var stop = exit.Token;
        _ = Task.Run(() => AgentServer.RunAsync(Wire.Name,
            request => Dispatcher.InvokeAsync(() => HandleCommandAsync(request)).Task.Unwrap(),
            () => Dispatcher.InvokeAsync(QuitAsync), stop));
        _ = Task.Run(AgentInstall.Ensure);
    }

    private object StatusData() => new
    {
        running = true, pid = Environment.ProcessId, version = RunningVersion,
        build = typeof(TrayApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        installed = Installed, mode = runner.Live ? "live" : "preview",
        syncing = runner.IsBusy, crossSyncing = watch.Busy, action = agentAction, updating, downloadPercent,
        canExit = !CannotExit && !updating && !agentExiting && agentAction is null,
        schedule = new { enabled = store.Get("scan_enabled") != "0", minutes = scanMinutes },
        pending = new { ratings = store.ReadPendingRatings(DateTimeOffset.UtcNow).Count,
            matches = runner.Mappings.Read().Length, uploads = store.Queue().Count },
        lastSync = runner.LastManual?.At, startsWithWindows = StartsWithWindows()
    };

    internal async Task<Reply> HandleCommandAsync(Request request)
    {
        if (request.Validate() is string error) return Reply.Error("invalid_arguments", error);
        if (stopping || agentExiting) return Reply.Error("stopping", "应用正在退出。");
        var name = request.Command;
        if (name == "status") return Reply.Success(StatusData());
        if (name == "services") return ServiceReport();
        if (name == "watch_status") return Reply.Success(watch.Status());
        if (name == "watch_list") return Page(request, watch.Items(request.Text("filter"), request.Text("source"), request.Text("kind")));
        if (name == "sync_last")
        {
            var report = runner.LastManual;
            return Page(request, report?.Lines ?? [], new { at = report?.At, message = report?.Message });
        }
        if (name == "matches_list")
            return Page(request, runner.Mappings.Read(request.Arguments.TryGetValue("deleted", out var deleted) && deleted.GetBoolean())
                .Select(m => new { key = m.Item.Key, title = m.Item.Display, episode = m.Item.IsEpisode, m.Deleted }));
        if (name == "ratings_list")
            return Page(request, store.ReadPendingRatings(DateTimeOffset.UtcNow).Select(RatingData));

        if (agentAction is not null || updating) return Busy();
        agentAction = name;
        try
        {
            switch (name)
            {
                case "quit":
                    if (CannotExit) return Busy();
                    agentExiting = true;
                    return Reply.Success(new { pid = Environment.ProcessId }, "quitting");
                case "sync_backfill":
                    if (runner.IsBusy || watch.Busy || authorizing || checking) return Busy();
                    if (request.Text("mode") == "live" && !runner.Live)
                        return Reply.Error("preview_mode", "请先在应用内启用实际同步。");
                    return await BackfillAsync(request);
                case "sync":
                    if (runner.IsBusy) return Busy();
                    if (request.Text("mode") != (runner.Live ? "live" : "preview"))
                        return Reply.Error("mode_mismatch", "同步模式与当前设置不一致，请先查询 status。");
                    var result = await ScanAsync(ScanTrigger.Manual);
                    if (result is null) return Busy();
                    var response = Reply.Success(new { read = result.Read.Success, count = result.Read.Items.Count,
                        result.Message, changes = result.Changes.Count, trakt = result.TraktHealth.ToString(), queued = store.Queue().Count });
                    if (!result.Read.Success)
                        return response with { Ok = false, Code = "read_failed", Message = "最近观看读取失败，请查看 sync last。" };
                    return result.TraktHealth is SyncHealth.TransferFailure or SyncHealth.AuthorizationRequired
                        ? response with { Ok = false, Code = "sync_incomplete", Message = "Trakt 同步未完成，请查看 sync last。" }
                        : response;
                case "services_check":
                    if (checking || authorizing || mcpSignIns.Count > 0) return Busy();
                    await CheckServicesAsync();
                    return ServiceReport();
                case "watch_login":
                    if (watch.Busy || checking || authorizing || mcpSignIns.Count > 0) return Busy();
                    var site = Enum.Parse<RatingSite>(request.Text("target")!, true);
                    if (site == RatingSite.Trakt && string.IsNullOrWhiteSpace(trakt.ClientId))
                        return Reply.Error("not_configured", "请先在设置中填写 Trakt Client ID。");
                    _ = site == RatingSite.Trakt ? SignInAsync(trakt.ClientId!) : CheckMcpServiceAsync(site, true);
                    return Reply.Success(new { target = request.Text("target") }, "started", "请在登录窗口完成操作。");
                case "watch_plan" or "watch_apply" or "watch_candidates" or "watch_confirm":
                    if (watch.Busy || authorizing || mcpSignIns.Count > 0) return Busy();
                    try { return WatchSelection(request); }
                    catch (WatchFailure e) { return Reply.Error("invalid_selection", e.Message); }
                case "watch_suggestions" or "watch_dismiss":
                    if (watch.Busy || authorizing || mcpSignIns.Count > 0) return Busy();
                    return await WatchMatchAsync(request);
                case "watch_restore":
                    if (watch.Busy || authorizing || mcpSignIns.Count > 0) return Busy();
                    if (watch.View is not null) return Reply.Success(watch.Status(), "already_active", "已有预览。");
                    if (!watch.CanRestore) return Reply.Error("no_preview", "本机没有可恢复的预览。");
                    watch.Restore();
                    return Reply.Success(watch.Status(), "started", "正在核对账号，请通过 watch status 查看结果。");
                case "watch_scan":
                case "watch_episodes":
                case "watch_repair":
                    if (watch.Busy || authorizing || mcpSignIns.Count > 0) return Busy();
                    if (name != "watch_scan" && watch.View is null)
                        return Reply.Error("no_preview", "请先扫描三端历史。");
                    watch.Start(resolve: !request.Arguments.TryGetValue("resolve", out var resolve) || resolve.GetBoolean(),
                        episodesOnly: name == "watch_episodes", repairOnly: name == "watch_repair");
                    return Reply.Success(watch.Status(), "started", "后台只读扫描已启动，请通过 watch status 查看结果。");
                case "ratings_check":
                    return await CheckRatingAsync(request.Text("key")!);
                case "matches_delete" or "matches_restore":
                    if (runner.IsBusy) return Busy();
                    bool remove = name == "matches_delete";
                    if (!runner.Mappings.SetDeleted(request.Text("key")!, remove))
                        return Reply.Error("not_found", "未在相应列表中找到该条目。");
                    RefreshPendingMatches(remove ? null : request.Text("key"));
                    return Reply.Success(new { key = request.Text("key"), deleted = remove });
                case "matches_candidates" or "matches_set":
                    var item = runner.Mappings.Read().FirstOrDefault(m => m.Item.Key == request.Text("key"))?.Item;
                    if (item is null) return Reply.Error("not_found", "未找到该待匹配条目。");
                    if (name == "matches_candidates")
                    {
                        if (trakt.ClientId is null) return Reply.Error("not_configured", "请先填写 Trakt Client ID。");
                        var show = request.Number("show", 0);
                        if (show > 0 && (!item.IsEpisode || item.Season.HasValue))
                            return Reply.Error("invalid_selection", "仅缺少季号的剧集需要选择季度。");
                        var choices = show > 0 ? await trakt.MatchSeasonsAsync(TraktSearch.For(item), show, item.Title, exit.Token)
                            : await trakt.RecentChoicesAsync(item, request.Text("query") ?? item.Title, exit.Token);
                        return Page(request, choices);
                    }
                    if (runner.IsBusy || authorizing) return Busy();
                    if (!TryTraktMapping(request.Text("trakt")!, item.IsEpisode, out var id, out var season))
                        return Reply.Error("invalid_mapping", "请提供与条目类型对应的 Trakt 链接或数字 ID。");
                    if (!await runner.SaveMappingAsync(item, id, season, exit.Token))
                        return Reply.Error("unmatched", "Trakt 未能验证对应条目。");
                    RefreshPendingMatches();
                    return Reply.Success(new { key = item.Key, trakt = id, season });
                case "schedule_set":
                    if (panel is not null) return Reply.Error("busy", "请先关闭设置窗口，避免覆盖正在编辑的选项。");
                    if (request.Arguments.TryGetValue("enabled", out var enabled))
                        store.Set("scan_enabled", enabled.GetBoolean() ? "1" : "0");
                    scanMinutes = request.Number("minutes", scanMinutes);
                    store.Set(ScanSchedule.IntervalKey, scanMinutes.ToString(CultureInfo.InvariantCulture));
                    ResetScanTimer();
                    return Reply.Success(new { enabled = store.Get("scan_enabled") != "0", minutes = scanMinutes });
                case "open":
                    switch (request.Text("view"))
                    {
                        case "settings": ShowPanel(false); break;
                        case "matches": ShowMatches(); break;
                        case "about": ShowAbout(); break;
                        case "ratings": ShowInbox(); break;
                        case "watch": ShowWatchWindow(); break;
                        case "rating":
                            if (FindPending(request.Text("key")!) is not { } draft) return MissingRating();
                            OpenRating(draft);
                            break;
                    }
                    return Reply.Success(new { opened = request.Text("view") });
                case "update_check" or "update_download" or "update_apply" or "update_install":
                    return await AgentUpdateAsync(request);
                default: return Reply.Error("unknown_command", "此命令不适用于当前应用版本。");
            }
        }
        catch (OperationCanceledException) { return Reply.Error("cancelled", "操作已取消或超时，请先核对状态。"); }
        catch (Exception) { return Reply.Error("operation_failed", "操作未完成，请检查连接和应用状态。"); }
        finally { agentAction = null; }
    }

    private static Reply Busy() => Reply.Error("busy", "请等待当前操作完成，重启或退出前请先关闭应用窗口。");

    private async Task<Reply> BackfillAsync(Request request)
    {
        if (request.Text("key") is not string key)
            return Page(request, runner.BackfillHeads().Select(i => new { i.Media.Key, title = i.Media.Label, i.Progress }));
        if (!trakt.IsAuthorized) return Reply.Error("authorization_required", "请先登录 Trakt。");
        var result = await runner.BackfillAsync(key, request.Text("plan"), exit.Token);
        if (result is null) return Reply.Error("plan_changed", "当前进度或缺集有变，请重新预览。");
        var reply = Reply.Success(new
        {
            key, result.Title, result.Plan,
            missing = result.Missing.Select(m => new { m.Key, title = m.Label, m.Season, m.Episode }),
            result.Confirmed, result.Notified, result.Message
        });
        return result.Confirmed is int count && count != result.Missing.Length
            ? reply with { Ok = false, Code = "sync_incomplete", Message = "部分集数尚未在 Trakt 确认，请重新核对。" }
            : reply;
    }

    private async Task<Reply> WatchMatchAsync(Request request)
    {
        if (watch.View is not { } view) return Reply.Error("no_preview", "请先恢复或扫描三端预览。");
        bool restore = request.Arguments.TryGetValue("restore", out var flag) && flag.GetBoolean();
        var row = view.Rows.FirstOrDefault(r => r.Key == request.Text("key") &&
            WatchController.Matches(r, restore ? "deleted" : "match"));
        if (row is null) return Reply.Error("not_found", "未在相应列表中找到该条目。");
        if (request.Command == "watch_dismiss")
            return watch.SetMatchDeleted(view, [row], !restore)
                ? Reply.Success(new { row.Key, deleted = !restore }) : Busy();
        var site = Enum.Parse<RatingSite>(request.Text("target")!, true);
        if (!WatchSuggestions.CanEdit(view, row, site))
            return Reply.Error("invalid_selection", "请选择可编辑的目标平台。");
        var options = WatchSuggestions.For(view, row, site);
        int show = request.Number("show", 0);
        if (show > 0 && (options.Source.Kind == Kind.Movie || options.Source.Season.HasValue))
            return Reply.Error("invalid_selection", "该条目无需选择季度。");
        var query = request.Text("query");
        if (options.Local.Length != 0 && query is null && show == 0) return Page(request, options.Local);
        return Page(request, await watch.SearchAsync(view, options, query ?? options.Query, exit.Token, show > 0 ? show : null));
    }

    private Reply WatchSelection(Request request)
    {
        if (request.Command == "watch_apply" && !watch.Live)
            return Reply.Error("mode_mismatch", "请先在应用中启用实际同步。");
        if (watch.View is not { } view) return Reply.Error("no_preview", "请先恢复或扫描三端预览。");
        string? key = request.Text("key");
        bool Valid(string digest) => string.Equals(request.Text("plan"), digest, StringComparison.OrdinalIgnoreCase);
        static Reply Changed() => Reply.Error("plan_changed", "计划已变化或没有相符的操作，请重新核对本地预览。");
        if (request.Command is "watch_candidates" or "watch_confirm")
        {
            var candidates = WatchCandidates.Build(view).Where(c => key is null || c.Key == key)
                .OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();
            string digest = WatchPlan.Hash(view, new { key, candidates });
            if (request.Command == "watch_candidates")
                return Page(request, candidates.Select(c => new { c.Key, title = c.Link.Media.Label,
                    trakt = c.Link.Media.Key, c.Link.WholeSeries, c.Link.Douban, c.Evidence }), new { plan = digest });
            if (candidates.Length == 0 || !Valid(digest)) return Changed();
            watch.ConfirmCandidates(view, candidates);
            return Reply.Success(new { confirmed = candidates.Length, status = watch.Status() });
        }
        var target = request.Text("target")!;
        var scope = request.Text("scope")!;
        var plan = WatchPlan.Build(view, Enum.Parse<RatingSite>(target, true), scope, key);
        var summary = new { target, scope, key, plan = plan.Digest, scanned = view.Snapshot.At,
            count = plan.Tasks.Length, watches = plan.Tasks.Count(t => t.AddWatch), ratings = plan.Tasks.Count(t => t.Rating.HasValue),
            review = plan.Tasks.Count(t => t.ManualReview), privateDouban = plan.Tasks.Any(t => t.Private) };
        if (request.Command == "watch_plan") return Reply.Success(summary);
        if (plan.Tasks.Length == 0 || !Valid(plan.Digest)) return Changed();
        watch.Start(requested: plan.Tasks.Select(t => t.Key).ToHashSet(), resolve: false);
        return Reply.Success(summary, "started", "已启动目标平台同步，请通过 watch status 查看进度。");
    }
    private static Reply MissingRating() => Reply.Error("not_found", "该条目不在当前账号的待评分列表中。");
    private Draft? FindPending(string key) => store.ReadPendingRatings(DateTimeOffset.UtcNow).FirstOrDefault(d => d.Media.Key == key);

    private static Reply Page<T>(Request request, IEnumerable<T> items, object? summary = null)
    {
        var rows = items.ToArray();
        var offset = request.Number("offset", 0);
        var page = rows.Skip(offset).Take(request.Number("limit", 20)).ToArray();
        return Reply.Success(new { total = rows.Length, offset, items = page, summary });
    }

    private Reply ServiceReport() => Reply.Success(new
    {
        services = Sites.Select(name =>
        {
            var state = store.GetJson<ServiceCheck>(ServiceKey(name));
            // External MCP launch errors may contain the full local path or process output.
            var network = name == "Trakt" || state?.Network is null or "MCP 已连接" or "连接超时"
                ? state?.Network : "连接失败";
            return new { name, network, login = state?.Account.Split(" · ")[0], checkedAt = state?.Checked };
        })
    });

    private static object RatingData(Draft draft) => new
    {
        key = draft.Media.Key, title = draft.Media.Label, selectedStars = draft.Stars, completed = draft.FullyPublished(),
        targets = RatingSites.For(draft.Media.Kind).Select(site => new
        {
            site = site.ToString().ToLowerInvariant(), rated = draft.Published(site),
            stars = draft.RecordedStars(site), scale = site.Stars(10)
        })
    };

    private async Task<Reply> CheckRatingAsync(string key)
    {
        var account = store.CurrentAccount;
        if (FindPending(key) is not { } draft) return MissingRating();
        if (!runner.Live) return Reply.Error("preview_mode", "预览模式不查询个人评分。");
        var checks = new Dictionary<string, string>();
        foreach (var site in RatingSites.For(draft.Media.Kind))
        {
            if (account != store.CurrentAccount) return Reply.Error("account_changed", "账号已切换。");
            if (draft.Published(site)) continue;
            try
            {
                var reason = await CheckPersonalAsync(draft, site, exit.Token);
                if (reason is not null) checks[site.ToString().ToLowerInvariant()] = reason;
            }
            catch (Exception) when (!exit.IsCancellationRequested)
            { checks[site.ToString().ToLowerInvariant()] = "查询失败，稍后重试。"; }
        }
        if (account != store.CurrentAccount || store.FindDraft(key) is not { } current)
            return Reply.Error("account_changed", "账号或条目已切换。");
        return Reply.Success(new { item = RatingData(current), pendingChecks = checks }, checks.Count == 0 ? "ok" : "partial");
    }
}
