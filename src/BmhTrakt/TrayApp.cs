using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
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
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly LocalStore store;
    private readonly RecentReader reader;
    private readonly TraktClient trakt;
    private readonly SyncRunner runner;
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon icon;
    private readonly DispatcherTimer timer;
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
            var sample = new RecentReader(() => null).Read(probe == "--probe-manual", CancellationToken.None,
                backgroundOnly: probe == "--probe");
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
        runner.DraftsChanged += NotifyPending;
        icon = new(Path.Combine(AppContext.BaseDirectory, "Sync.ico"), Forms.SystemInformation.SmallIconSize);
        tray = new() { Icon = icon, Text = "爆米花 → Trakt" };
        timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        timer.Tick += async (_, _) => await ScanAsync(false);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var notifications = AppNotificationManager.Default;
        notifications.NotificationInvoked += (_, arguments) => DispatchNotification(arguments.Argument);
        notifications.Register();
        var args = AppInstance.GetCurrent().GetActivatedEventArgs();
        var instance = AppInstance.FindOrRegisterForKey("BmhTrakt.Desktop");
        if (!instance.IsCurrent)
        {
            Task.Run(async () => await instance.RedirectActivationToAsync(args)).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        instance.Activated += (_, arguments) => Dispatcher.BeginInvoke(() =>
        {
            if (arguments.Data is AppNotificationActivatedEventArgs action) OnNotification(action.Argument);
            else ShowPanel(false);
        });
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("立即同步", null, async (_, _) => { ShowPanel(true); await ScanAsync(true); });
        menu.Items.Add("待匹配条目", null, (_, _) => ShowMatches());
        menu.Items.Add("待评分", null, (_, _) => ShowInbox());
        menu.Items.Add("检查连接与登录", null, (_, _) => ShowPanel(false));
        startup = new Forms.ToolStripMenuItem("开机启动") { Checked = StartsWithWindows() };
        startup.Click += (_, _) => ToggleStartup();
        menu.Items.Add(startup);
        var updates = new Forms.ToolStripMenuItem("检查更新");
        updates.Click += async (_, _) => await CheckUpdatesAsync(updates);
        menu.Items.Add(updates);
        menu.Items.Add("关于", null, (_, _) => ShowAbout());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Shutdown());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowInbox();
        tray.Visible = true;
        timer.Start();
        if (args.Data is AppNotificationActivatedEventArgs opening) DispatchNotification(opening.Argument);
        else if (e.Args.Contains("--settings", StringComparer.Ordinal)) ShowPanel(false);
    }

    private string? lastScanMessage;

    private async Task ScanAsync(bool manual)
    {
        try
        {
            var result = await runner.RunAsync(manual, exit.Token);
            if (result is null)
            {
                if (manual) UpdateStatus("正在检查最近观看。");
                return;
            }
            UpdateStatus(result.Message);
            RefreshPreview();
            NotifyMatches();
            if (runner.Live)
            {
                var source = result.Read.Success ? SyncHealth.Healthy
                    : result.Read.ActionableFailure ? SyncHealth.SourceFailure : SyncHealth.Unknown;
                ObserveIncident("source", source);
                ObserveIncident("trakt", result.TraktHealth);
            }
        }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
    }

    private void UpdateStatus(string message)
    {
        lastScanMessage = message;
        if (scanStatus is not null) scanStatus.Text = message;
    }

    private void NotifyPending()
    {
        foreach (var draft in store.ReadDrafts().Where(item => item.State == "new"))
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
            notification.Tag = $"{(int)draft.Media.Kind}-{draft.Media.Id.ToString(CultureInfo.InvariantCulture)}";
            notification.Group = "ratings";
            if (TryShowNotification(notification)) store.SaveDraft(draft with { State = "pending" });
        }
    }

    private void DispatchNotification(string arguments) => Dispatcher.BeginInvoke(() => OnNotification(arguments));

    private void OnNotification(string arguments)
    {
        var query = HttpUtility.ParseQueryString(arguments);
        switch (query["action"])
        {
            case "match":
                ShowMatches(query["id"]);
                return;
            case "account":
                ShowPanel(true);
                traktLoginButton?.BringIntoView();
                traktLoginButton?.Focus();
                return;
            case "sync":
                ShowPanel(true);
                scanStatus?.BringIntoView();
                return;
            case "source":
                ShowPanel(true);
                sourcePath?.BringIntoView();
                sourcePath?.Focus();
                return;
        }
        if (query["id"] is not string key || store.FindDraft(key) is not { } draft) return;
        switch (query["action"])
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
            MessageBox.Show(ex.Message, "开机启动", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!stopping)
        {
            stopping = true;
            timer.Stop();
            exit.Cancel();
            tray.Visible = false;
            tray.Dispose();
            icon.Dispose();
            http.Dispose();
        }
        base.OnExit(e);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
    private static extern IntPtr ForegroundWindow();
}
