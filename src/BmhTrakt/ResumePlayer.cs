using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace BmhTrakt;

internal sealed class PlaybackInterrupted(string message) : InvalidOperationException(message);

internal sealed record VerifiedResume(RecentItem Card, bool LocalLeads);

internal sealed partial class RecentReader
{
    // The CLI selects an exact library resource. Windows media controls seek the actual stream,
    // including under AutoBlack where a simulated click would land on the cover window.
    internal static uint? InputStamp => LastInput();

    internal static string? WriteInputInterruption(ScanTrigger trigger, uint? initial, uint? current, uint now)
    {
        if (trigger == ScanTrigger.Manual) return null;
        if (initial is null || current is null) return "无法确认键鼠状态。";
        if (current != initial) return "检测到新的键鼠操作。";
        return unchecked(now - initial.Value) < 2000 ? "正在操作电脑。" : null;
    }

    public async Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger,
        Func<CancellationToken, Task<string[]>> aliases, Func<bool> live, Action opening, uint? input, CancellationToken stop)
    {
        var foreground = GetForegroundWindow();
        void Guard()
        {
            stop.ThrowIfCancellationRequested();
            if (!live()) throw new InvalidOperationException("已切换到预览模式。");
            if (!DesktopAvailable()) throw new PlaybackInterrupted("桌面已锁定。");
            if (WriteInputInterruption(trigger, input, LastInput(), (uint)Environment.TickCount) is { } interruption)
                throw new PlaybackInterrupted(interruption);
            if (trigger != ScanTrigger.Manual && AutoBlackWait(AutoBlackScreen.Read()) is { } reason)
                throw new InvalidOperationException(reason);
        }
        async Task LibraryOnlyAsync()
        {
            var wait = Stopwatch.StartNew();
            while (true)
            {
                Guard();
                var activity = InspectClient().Activity;
                if (activity is ClientActivity.Library or ClientActivity.Closed) return;
                if (activity == ClientActivity.Playing) throw new PlaybackInterrupted("检测到已有播放，请在播放结束后同步。");
                if (trigger != ScanTrigger.Manual || wait.Elapsed >= TimeSpan.FromMinutes(2))
                    throw new InvalidOperationException("爆米花媒体库窗口尚未就绪。");
                await Task.Delay(250, stop);
            }
        }

        await LibraryOnlyAsync();
        var cli = FindCli();
        var initial = InspectClient();
        Process? launched = null;
        IntPtr player = default;
        int? libraryProcess = null;
        bool requested = false;
        bool owned = false;
        var media = cloud.Media;
        string? title = null;
        bool seasonRequired = false;
        bool Matches(RecentItem card) => title is not null && RecentItem.Normalize(card.Title) == RecentItem.Normalize(title) &&
            (card.Year is null || media.Year is null || card.Year == media.Year) && card.Episode == media.Episode &&
            (card.Season == media.Season || card.Season is null && !seasonRequired);
        bool MatchesPlayer(IntPtr handle)
        {
            var root = AutomationElement.FromHandle(handle);
            var caption = root.FindFirst(TreeScope.Descendants, Id("TitleText"))?.Current.Name ?? root.Current.Name;
            return RecentCaption.Parse([caption], 0) is { } card && Matches(card);
        }
        var original = initial.Library != IntPtr.Zero && Placement(initial.Library) is { } placement
            ? new WindowState(placement, IsWindowVisible(initial.Library)) : (WindowState?)null;
        try
        {
            if (initial.Activity == ClientActivity.Closed)
            {
                var exe = FindExecutable() ?? throw new FileNotFoundException("找不到爆米花客户端。");
                await LibraryOnlyAsync();
                launched = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)!, WindowStyle = ProcessWindowStyle.Hidden });
                for (int i = 0; i < 60 && InspectClient().Activity != ClientActivity.Library; i++)
                {
                    Guard();
                    await Task.Delay(200, stop);
                }
            }
            if (trigger == ScanTrigger.Manual)
            {
                var wait = Stopwatch.StartNew();
                while (true)
                {
                    Guard();
                    var status = (await CliAsync(cli, stop, "doctor")).Text("status");
                    if (status == "ready") break;
                    if (status is not ("service_unavailable" or "not_running") || wait.Elapsed >= TimeSpan.FromMinutes(2))
                        throw new InvalidOperationException("爆米花媒体库服务尚未就绪：" + status);
                    await Task.Delay(350, stop);
                }
            }
            string type = media.Kind == Kind.Movie ? "2" : "3";
            string tmdb = cloud.Tmdb!.Value.ToString(CultureInfo.InvariantCulture);
            async Task<string?> Lookup(string query)
            {
                var matches = new List<string>();
                for (int page = 1; ; page++)
                {
                    await LibraryOnlyAsync();
                    var data = await CliAsync(cli, stop, "search", "--keyword", query, "--types", type, "--page",
                        page.ToString(CultureInfo.InvariantCulture));
                    matches.AddRange(data.Prop("items").Items().Where(i => i.Number("source") == 0 &&
                        i.Number("media_type")?.ToString(CultureInfo.InvariantCulture) == type && i.Text("tmdb_id") == tmdb)
                        .Select(i => i.Text("title")).OfType<string>());
                    if (matches.Count > 1) throw new InvalidDataException("媒体库内存在多个对应片源。");
                    if (data.Prop("has_more").ValueKind != JsonValueKind.True) return matches.SingleOrDefault();
                    if (data.Number("next_page") != page + 1) throw new InvalidDataException("媒体库搜索分页异常。");
                }
            }
            title = await Lookup(media.Title);
            if (title is null)
                foreach (var alias in await aliases(stop))
                    if ((title = await Lookup(alias)) is not null) break;
            if (title is null) throw new InvalidDataException("媒体库未找到对应 TMDB 条目。");
            var args = new List<string> { "play", "--media-type", type, "--tmdb-id", tmdb };
            if (media.Kind == Kind.Episode)
            {
                await LibraryOnlyAsync();
                var show = await CliAsync(cli, stop, "episodes", "--tmdb-id", tmdb);
                seasonRequired = show.Prop("seasons").Items().Count(s => s.Prop("episodes").Items()
                    .Any(ep => ep.Number("index") == media.Episode && ep.Prop("has_source").ValueKind == JsonValueKind.True)) > 1;
                var episodes = show.Prop("seasons").Items().Where(s => s.Number("index") == media.Season)
                    .SelectMany(s => s.Prop("episodes").Items()).Where(ep => ep.Number("index") == media.Episode &&
                        ep.Prop("has_source").ValueKind == JsonValueKind.True);
                if (episodes.Count() != 1) throw new InvalidDataException("媒体库未找到唯一可播放的目标单集。");
                args.AddRange(["--season", media.Season!.Value.ToString(CultureInfo.InvariantCulture),
                    "--episode", media.Episode!.Value.ToString(CultureInfo.InvariantCulture)]);
            }
            await LibraryOnlyAsync();
            var library = InspectClient().Library;
            if (library == IntPtr.Zero) throw new InvalidOperationException("爆米花媒体库尚未就绪。");
            GetWindowThreadProcessId(library, out uint pid);
            libraryProcess = (int)pid;
            opening();
            requested = true;
            var accepted = await CliAsync(cli, stop, args.ToArray());
            if (accepted.Prop("accepted").ValueKind != JsonValueKind.True)
                throw new InvalidOperationException("播放器未接受打开请求。");
            GlobalSystemMediaTransportControlsSession? session = null;
            TimeSpan duration = default;
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(stop);
            for (int i = 0; i < 100; i++)
            {
                Guard();
                var candidate = InspectClient(processOnly: libraryProcess).Player;
                if (candidate != IntPtr.Zero && MatchesPlayer(candidate))
                {
                    player = candidate;
                    owned = true;
                    var sessions = manager.GetSessions().Where(s => s.SourceAppUserModelId.Equals("BaoMiHua.exe",
                        StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (sessions.Length == 1 && sessions[0].GetPlaybackInfo().Controls.IsPlaybackPositionEnabled)
                    {
                        session = sessions[0];
                        duration = session.GetTimelineProperties().EndTime;
                        if (duration > TimeSpan.Zero && session.GetPlaybackInfo().PlaybackStatus is PlaybackStatus.Playing or PlaybackStatus.Paused) break;
                    }
                }
                await Task.Delay(200, stop);
            }
            void PlayerOnly()
            {
                Guard();
                if (!owned || InspectClient().Player != player || !MatchesPlayer(player)) throw new InvalidOperationException("无法确认目标播放窗口。");
            }
            PlayerOnly();
            if (session is null || duration <= TimeSpan.Zero) throw new InvalidOperationException("播放器未提供可定位的媒体会话。");
            // Startup can briefly advertise the previous timeline before the player has opened the new file.
            // Wait for a confirmed pause before positioning or closing the stream.
            async Task PauseAsync()
            {
                for (int i = 0; i < 25; i++)
                {
                    PlayerOnly();
                    if (session.GetPlaybackInfo().PlaybackStatus == PlaybackStatus.Paused)
                    {
                        await Task.Delay(400, stop);
                        if (session.GetPlaybackInfo().PlaybackStatus == PlaybackStatus.Paused) return;
                    }
                    else if (session.GetPlaybackInfo().PlaybackStatus == PlaybackStatus.Playing)
                        await session.TryPauseAsync().AsTask(stop);
                    await Task.Delay(150, stop);
                }
                throw new InvalidOperationException("播放器未确认暂停。");
            }
            await PauseAsync();
            var target = duration * (cloud.Progress / 100);
            // Never move a more advanced position backwards, even when Recent Watching had no card.
            var seek = AutomationElement.FromHandle(player).FindFirst(TreeScope.Descendants, SeekMarker);
            if (seek?.TryGetCurrentPattern(RangeValuePattern.Pattern, out var patternBefore) != true)
                throw new InvalidOperationException("无法读取播放器当前进度。");
            var before = ((RangeValuePattern)patternBefore).Current;
            if (before.Maximum <= before.Minimum) throw new InvalidOperationException("影片时长尚未就绪。");
            var position = duration * ((before.Value - before.Minimum) / (before.Maximum - before.Minimum));
            bool localLeads = position > target + TimeSpan.FromSeconds(2);
            if (position > target) target = position;
            PlayerOnly();
            if (!await session.TryChangePlaybackPositionAsync(target.Ticks).AsTask(stop))
                throw new InvalidOperationException("播放器拒绝定位。");
            bool reached = false;
            for (int i = 0; i < 25; i++)
            {
                PlayerOnly();
                var slider = AutomationElement.FromHandle(player).FindFirst(TreeScope.Descendants, SeekMarker);
                if (slider?.TryGetCurrentPattern(RangeValuePattern.Pattern, out var pattern) == true)
                {
                    var range = ((RangeValuePattern)pattern).Current;
                    if (range.Maximum > range.Minimum && Math.Abs((range.Value - range.Minimum) /
                        (range.Maximum - range.Minimum) * duration.TotalSeconds - target.TotalSeconds) <= 2)
                    { reached = true; break; }
                }
                await Task.Delay(200, stop);
            }
            if (!reached) throw new InvalidOperationException("播放器未到达目标位置。");
            await Task.Delay(400, stop);
            PlayerOnly();
            await PauseAsync();
            PlayerOnly();
            ClosePlayer(player);
            for (int i = 0; i < 50 && InspectClient().Player == player; i++) { Guard(); await Task.Delay(100, stop); }
            await LibraryOnlyAsync();
            owned = false;
            requested = false;
            string verification = "未找到对应条目";
            for (int i = 0; i < 3; i++)
            {
                await Task.Delay(500, stop);
                await LibraryOnlyAsync();
                var recent = Read(trigger == ScanTrigger.Manual ? trigger : ScanTrigger.Scheduled, stop);
                Guard();
                var cards = recent.Items.Where(Matches).ToArray();
                verification = !recent.Success ? recent.Message : cards.Length == 1
                    ? $"实际 {cards[0].Progress:0.##}%，目标 {target / duration * 100:0.##}%" : $"对应条目 {cards.Length} 条";
                if (recent.Success && cards.Length == 1 &&
                    Math.Abs(cards[0].Progress / 100 * duration.TotalSeconds - target.TotalSeconds) <= 2)
                    return new(cards[0], localLeads);
            }
            throw new InvalidOperationException($"最近观看未确认保存目标位置（{verification}）。");
        }
        finally
        {
            if ((trigger == ScanTrigger.Manual || LastInput() == input) && DesktopAvailable())
            {
                // With concurrent input, only close a player still showing our requested title.
                if (requested && libraryProcess.HasValue && InspectClient(processOnly: libraryProcess).Player is var opened &&
                    opened != IntPtr.Zero && (!owned || opened == player) && (LastInput() == input || MatchesPlayer(opened)))
                    ClosePlayer(opened);
                if (launched is not null) CloseLaunched(launched, trigger, input);
                else if (original is { } state && InspectClient().Activity == ClientActivity.Library)
                    RestoreWindow(initial.Library, state, null);
                if (LastInput() == input && foreground != IntPtr.Zero && IsClientSurface(GetForegroundWindow()) && foreground != GetForegroundWindow())
                    SetForegroundWindow(foreground);
            }
            launched?.Dispose();
        }
    }

    private static void ClosePlayer(IntPtr handle)
    {
        var button = AutomationElement.FromHandle(handle).FindFirst(TreeScope.Descendants, Id("Close"));
        if (button?.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) == true)
            ((InvokePattern)pattern).Invoke();
        else PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
    }

    private static string FindCli()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var skillRoot = Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex");
        var paths = new[] { Path.Combine(skillRoot, "skills", "netease-baomihua-player", "bin") }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator));
        return paths.Where(p => Path.IsPathFullyQualified(p)).Select(p => Path.Combine(p, "bmh-cli.exe"))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException("找不到 bmh-cli.exe。请安装爆米花播放器技能或将 CLI 加入 PATH。");
    }

    internal static JsonElement ReadCliData(string output, int exitCode)
    {
        // Auto-starting the client can print a startup result before the command result.
        ReadOnlySpan<byte> remaining = System.Text.Encoding.UTF8.GetBytes(output);
        JsonElement data = default;
        while (true)
        {
            remaining = remaining.TrimStart(" \t\r\n"u8);
            if (remaining.IsEmpty) break;
            var reader = new Utf8JsonReader(remaining);
            using var document = JsonDocument.ParseValue(ref reader);
            var result = document.RootElement;
            if (result.Prop("success").ValueKind != JsonValueKind.True)
                throw new IOException("爆米花 CLI 未完成请求：" + result.Prop("error").Text("code"));
            data = result.Prop("data").Clone();
            remaining = remaining[(int)reader.BytesConsumed..];
        }
        if (exitCode != 0 || data.ValueKind != JsonValueKind.Object) throw new IOException("爆米花 CLI 未返回有效结果。");
        return data;
    }

    private static async Task<JsonElement> CliAsync(string cli, CancellationToken stop, params string[] args)
    {
        var info = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        info.ArgumentList.Add("--json");
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("无法启动爆米花 CLI。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, error, process.WaitForExitAsync(timeout.Token));
            return ReadCliData(await output, process.ExitCode);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException("爆米花 CLI 请求超时。"); }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
