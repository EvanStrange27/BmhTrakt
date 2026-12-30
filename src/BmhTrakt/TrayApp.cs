using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Forms = System.Windows.Forms;

namespace BmhTrakt;

internal sealed partial class TrayApp : Application
{
    private const string AppName = "爆米花同步";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly CancellationTokenSource exit = new();
    private readonly HttpClient http = new(new TraktHttpHandler()) { Timeout = TimeSpan.FromSeconds(12) };
    private readonly LocalStore store;
    private readonly RecentReader reader;
    private readonly TraktClient trakt;
    private readonly SyncRunner runner;
    private readonly AudienceCache audienceCache;
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon icon;
    private readonly DispatcherTimer timer;
    private readonly ScanSchedule schedule = new();
    private int scanMinutes;
    private PlaybackMonitor? playback;
    private RatingNotifications? ratingNotifications;
    private readonly string exePath = Environment.ProcessPath!;
    private Window? panel;
    private Forms.ToolStripMenuItem? startup;
    private bool stopping;

    [STAThread]
    public static int Main(string[] args)
    {
        Velopack.VelopackApp.Build().Run();
        if (args is ["--probe-autoblack", var report])
        {
            File.WriteAllText(report, AutoBlackScreen.Read().ToString());
            return 0;
        }
        if (args is [var probe, var path] && probe is "--probe" or "--probe-recovery" or "--probe-manual")
        {
            var foreground = ForegroundWindow();
            var reader = new RecentReader(() => null);
            var manual = probe == "--probe-manual";
            ReadResult sample;
            try
            {
                using var temporary = manual ? reader.BeginManualScan(CancellationToken.None) : null;
                sample = reader.Read(manual ? ScanTrigger.Manual : ScanTrigger.Scheduled, CancellationToken.None,
                    backgroundOnly: probe == "--probe");
            }
            catch (Exception error) when (manual) { sample = new(false, error.Message, []); }
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new
            {
                sample.Success, sample.Message, count = sample.Items.Count,
                episodes = sample.Items.Count(x => x.IsEpisode), movies = sample.Items.Count(x => !x.IsEpisode),
                foregroundUnchanged = foreground == ForegroundWindow()
            }));
            return sample.Success ? 0 : 2;
        }
        var app = new TrayApp(new LocalStore(Path.Combine(LocalStore.AppData, "state.sqlite")));
        return app.Run();
    }

    internal TrayApp(LocalStore store)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        this.store = store;
        reader = new(() => store.Get("bmh_exe"));
        trakt = new(store, http);
        runner = new(store, reader, trakt);
        watch = new(store, runner, trakt, McpGate, exit.Token);
        runner.DraftsChanged += NotifyPending;
        audienceCache = new(store, TimeProvider.System, AudienceBrowser.ReadTargetAsync, exit.Token);
        icon = new(Path.Combine(AppContext.BaseDirectory, "Sync.ico"), Forms.SystemInformation.SmallIconSize);
        tray = new() { Icon = icon, Text = "爆米花 ↔ Trakt" };
        scanMinutes = ScanSchedule.TryMinutes(store.Get(ScanSchedule.IntervalKey), out int saved) ? saved : ScanSchedule.DefaultMinutes;
        timer = new DispatcherTimer();
        timer.Tick += async (_, _) =>
        {
            var now = Environment.TickCount64;
            bool due = schedule.TakeScheduled(scanMinutes, now);
            timer.Interval = schedule.UntilScheduled(now);
            if (due) await ScanAsync(false);
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var notifications = AppNotificationManager.Default;
        notifications.NotificationInvoked += (_, arguments) => DispatchNotification(arguments);
        notifications.Register();
        var args = AppInstance.GetCurrent().GetActivatedEventArgs();
        var instance = AppInstance.FindOrRegisterForKey("BmhTrakt.Desktop");
        if (!instance.IsCurrent)
        {
            Task.Run(async () => await instance.RedirectActivationToAsync(args)).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        instance.Activated += (_, arguments) =>
        {
            if (arguments.Data is AppNotificationActivatedEventArgs action) DispatchNotification(action);
            else Dispatcher.BeginInvoke(() => ShowPanel(false));
        };
        var menu = new Forms.ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = true };
        var sync = menu.Items.Add("立即同步", null, async (_, _) => await SyncFromTrayAsync());
        menu.Items.Add("最近观看", null, (_, _) => ShowPanel(true, SettingsPage.Recent));
        menu.Items.Add("跨平台同步", null, (_, _) => ShowWatchWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("待匹配条目", null, (_, _) => ShowMatches());
        menu.Items.Add("待评分", null, (_, _) => ShowInbox());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("检查连接与登录", null, (_, _) => ShowPanel(false));
        startup = new Forms.ToolStripMenuItem("开机启动") { Checked = StartsWithWindows() };
        startup.Click += (_, _) => ToggleStartup();
        menu.Items.Add(startup);
        var updates = new Forms.ToolStripMenuItem("检查更新");
        updates.Click += async (_, _) => await CheckUpdatesAsync(updates);
        menu.Items.Add(updates);
        menu.Items.Add("关于", null, (_, _) => ShowAbout());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, async (_, _) => await QuitAsync());
        menu.Opening += (_, _) =>
        {
            sync.Text = runner.IsBusy ? "同步进行中…" : runner.Live ? "立即同步" : "立即同步（仅预览）";
            sync.Enabled = !runner.IsBusy;
            Ui.StyleMenu(menu);
        };
        tray.ContextMenuStrip = menu;
        // NotifyIcon raises MouseDoubleClick on the second press. Start after the user's release.
        bool doubleClickPending = false;
        tray.MouseDoubleClick += (_, e) => doubleClickPending = e.Button == Forms.MouseButtons.Left;
        tray.MouseUp += async (_, e) =>
        {
            if (!doubleClickPending || e.Button != Forms.MouseButtons.Left) return;
            doubleClickPending = false;
            await SyncFromTrayAsync();
        };
        tray.Visible = true;
        StartAgentServer();
        StartWatchTimer();
        ResetScanTimer();
        store.RatingsChanged += WakeImdbChecks;
        ratingNotifications = new(store, Dispatcher);
        imdbWorker = RunImdbChecksAsync(exit.Token);
        playback = new PlaybackMonitor(Dispatcher, OnPlaybackObservation, () => schedule.HasPlaybackRequest, () => runner.PlaybackRevision);
        if (args.Data is AppNotificationActivatedEventArgs opening) DispatchNotification(opening);
        else if (e.Args.Contains("--settings", StringComparer.Ordinal)) ShowPanel(false);
    }

    private string? lastScanMessage;

    private async Task ScanAsync(bool manual) =>
        await ScanAsync(manual ? ScanTrigger.Manual : ScanTrigger.Scheduled);

    private async Task SyncFromTrayAsync()
    {
        var result = await ScanAsync(ScanTrigger.Manual);
        if (!stopping) tray.ShowBalloonTip(4000, AppName, result is null ? "同步正在进行中。" : lastScanMessage!, Forms.ToolTipIcon.Info);
    }

    private void ResetScanTimer()
    {
        timer.Stop();
        if (store.Get("scan_enabled") == "0") return;
        var now = Environment.TickCount64;
        schedule.ResetInterval(scanMinutes, now);
        timer.Interval = schedule.UntilScheduled(now);
        timer.Start();
    }

    private async void OnPlaybackObservation(ClientActivity activity)
    {
        if (stopping || runner.WritingPlayback) return;
        var now = Environment.TickCount64;
        schedule.Observe(activity, now);
        if (runner.IsBusy || schedule.ReadyPlayback(activity, now) is not int revision) return;
        var result = await ScanAsync(ScanTrigger.PlaybackExit);
        if (result is not null)
            schedule.FinishPlayback(revision, Environment.TickCount64, result.Read.Success, result.Read.ActionableFailure);
    }

    private async Task<Preview?> ScanAsync(ScanTrigger trigger)
    {
        if (stopping || agentExiting) return null;
        var account = store.CurrentAccount;
        try
        {
            var result = await runner.RunAsync(trigger, exit.Token);
            if (stopping) return null;
            if (result is null)
            {
                if (trigger == ScanTrigger.Manual) UpdateStatus("正在检查最近观看。");
                return null;
            }
            UpdateStatus(trigger == ScanTrigger.Manual ? result.Message : "后台检查 · " + result.Message);
            RefreshPreview();
            NotifyMatches();
            if (runner.Live && result.Changes.Any(c => c.Watched)) watch.CheckDue(early: true);
            if (runner.Live)
            {
                var source = result.Read.Success ? SyncHealth.Healthy
                    : result.Read.ActionableFailure ? SyncHealth.SourceFailure : SyncHealth.Unknown;
                ObserveIncident("source", source);
                ObserveIncident("trakt", result.TraktHealth);
            }
            if (result.AudienceCandidates is { } candidates)
                _ = Dispatcher.InvokeAsync(async () =>
                {
                    if (stopping || store.CurrentAccount != account) return;
                    try
                    {
                        audienceCache.Enqueue(candidates);
                        await audienceCache.DrainAsync();
                    }
                    catch (Exception error) { Trace.TraceWarning("预载观众评分失败：{0}", error.Message); }
                }, DispatcherPriority.Background);
            return result;
        }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
        return null;
    }

    private void UpdateStatus(string message)
    {
        lastScanMessage = message;
        if (scanStatus is not null) scanStatus.Text = message;
    }

    private void NotifyPending()
    {
        foreach (var draft in store.ReadPendingRatings(DateTimeOffset.UtcNow).Where(item => item.State == "new"))
        {
            var subject = draft.Media.Kind switch
            {
                Kind.Movie => "电影评分", Kind.Episode => "单集评分", _ => "整季评分"
            };
            AppNotificationButton Button(string title, string action) => new AppNotificationButton(title)
                .AddArgument("id", draft.Media.Key).AddArgument("action", action);
            var notification = new AppNotificationBuilder().AddArgument("id", draft.Media.Key).AddArgument("action", "rate")
                .AddText(subject).AddText(draft.Media.Label)
                .AddButton(Button("去评分", "rate")).AddButton(Button("稍后", "later"))
                .AddButton(Button("跳过", "skip")).BuildNotification();
            notification.Tag = RatingNotifications.Tag(draft.Media);
            notification.Group = RatingNotifications.Group;
            if (TryShowNotification(notification)) store.SaveDraft(draft with { State = "pending" });
        }
    }

    private void DispatchNotification(AppNotificationActivatedEventArgs activation)
    {
        var arguments = activation.Arguments;
        if (!arguments.TryGetValue("action", out var action)) return;
        arguments.TryGetValue("id", out var key);
        Dispatcher.BeginInvoke(() => OnNotification(action, key));
    }

    private void OnNotification(string action, string? key)
    {
        switch (action)
        {
            case "match":
                ShowMatches(key);
                return;
            case "account":
                ShowPanel(true);
                var login = serviceRows["Trakt"].Login;
                login.BringIntoView();
                login.Focus();
                return;
            case "watch":
                ShowWatchWindow();
                return;
            case "sync":
                ShowPanel(true, SettingsPage.Recent);
                scanStatus?.BringIntoView();
                return;
            case "source":
                ShowPanel(true, SettingsPage.Recent);
                sourcePath?.BringIntoView();
                sourcePath?.Focus();
                return;
        }
        if (key is null || store.FindDraft(key) is not { } draft || draft.FullyPublished()) return;
        switch (action)
        {
            case "skip":
                store.SaveDraft(draft with { State = "skipped" });
                break;
            case "later":
                if (draft.State != "skipped") store.SaveDraft(draft with { State = "pending" });
                break;
            case "rate":
                OpenRating(draft);
                break;
        }
    }

    private bool StartsWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("BmhTrakt") is string value && value == StartupCommand;
    }

    private string StartupCommand => $"\"{exePath}\"";

    private void ToggleStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (StartsWithWindows()) key.DeleteValue("BmhTrakt", false);
            else key.SetValue("BmhTrakt", StartupCommand);
            if (startup is not null) startup.Checked = StartsWithWindows();
        }
        catch (Exception ex)
        {
            new Ui().Inform("无法更改开机启动设置", ex.Message);
        }
    }

    private async Task QuitAsync()
    {
        if (stopping) return;
        stopping = true;
        timer.Stop();
        watchTimer?.Stop();
        playback?.Dispose();
        playback = null;
        exit.Cancel();
        await watch.WaitAsync();
        await runner.WaitUntilIdleAsync();
        if (imdbWorker is not null)
            try { await imdbWorker; } catch (OperationCanceledException) { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopping = true;
        timer.Stop();
        store.RatingsChanged -= WakeImdbChecks;
        ratingNotifications?.Dispose();
        playback?.Dispose();
        exit.Cancel();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        icon.Dispose();
        http.Dispose();
        base.OnExit(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr ForegroundWindow();
}
