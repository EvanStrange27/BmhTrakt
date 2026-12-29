using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace BmhTrakt;

internal sealed record ServiceCheck(string Network, string Account, DateTimeOffset Checked);

internal sealed partial class TrayApp
{
    private static readonly string[] Sites = ["Trakt", "IMDb", "豆瓣"];
    private readonly Dictionary<string, (TextBlock Label, Button Login)> serviceRows = new();
    private readonly SemaphoreSlim imdbMcpGate = new(1, 1);
    private readonly SemaphoreSlim doubanMcpGate = new(1, 1);
    private readonly HashSet<RatingSite> mcpSignIns = new();

    private SemaphoreSlim McpGate(RatingSite site) => site == RatingSite.Imdb ? imdbMcpGate : doubanMcpGate;
    private TextBlock? scanStatus;
    private TextBox? previewText;
    private ListBox? unmatched;
    private TextBox? sourcePath;
    private bool checking;
    private bool authorizing;

    private TabControl? pages;
    private Action? refreshAccounts;
    private Action<string?>? refreshMatches;
    private event Action? SyncModeChanged;
    private enum SettingsPage { Accounts, Recent, Matches }

    private void ShowPanel(bool statusOnly, SettingsPage page = SettingsPage.Accounts)
    {
        panel ??= CreateSettingsWindow();
        pages!.SelectedIndex = (int)page;
        if (panel.WindowState == WindowState.Minimized) panel.WindowState = WindowState.Normal;
        panel.Show();
        panel.Activate();
        if (!statusOnly) _ = CheckServicesAsync();
    }

    internal Window CreateSettingsWindow()
    {
        var ui = new Ui();
        var body = new DockPanel { Margin = new Thickness(24, 20, 24, 14) };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        var icon = ui.ServiceIcon("BmhTrakt", 34);
        icon.Margin = new Thickness(0, 0, 10, 0);
        header.Children.Add(icon);
        header.Children.Add(ui.Label("爆米花同步", 22));
        var live = new CheckBox
        {
            Content = "启用实际双向同步和评分通知", IsChecked = runner.Live,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0), FontSize = 13,
            ToolTip = "关闭时仅预览，不会写入观看记录或发布评分。"
        };
        live.SetResourceReference(FrameworkElement.StyleProperty, "Switch");
        header.Children.Add(live);
        DockPanel.SetDock(header, Dock.Top);
        body.Children.Add(header);

        var tabs = pages = new TabControl();
        AutomationProperties.SetName(tabs, "同步与账号");
        var window = ui.Window("爆米花同步 · 设置", 670, 698, body, scrollable: false);
        void AddPage(string name, Panel page)
        {
            tabs.Items.Add(new TabItem { Header = name, Content = Ui.Scroll(page) });
        }
        AddPage("连接与登录", AccountSettings(ui));
        AddPage("最近观看", RecentSettings(ui, live));
        AddPage("待匹配条目", MatchSettings(ui, live));
        tabs.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource == tabs && tabs.SelectedItem is TabItem active)
                window.Title = $"爆米花同步 · {active.Header}";
        };
        tabs.SelectedIndex = 0;
        body.Children.Add(tabs);

        live.Click += (_, _) =>
        {
            runner.Live = live.IsChecked == true;
            watch.ModeChanged();
            SyncModeChanged?.Invoke();
            if (runner.Live) WakeImdbChecks();
        };
        window.Closed += (_, _) =>
        {
            panel = null;
            pages = null;
            refreshAccounts = null;
            refreshMatches = null;
            scanStatus = null;
            previewText = null;
            unmatched = null;
            sourcePath = null;
            serviceRows.Clear();
        };
        RefreshPreview();
        return window;
    }

    // Put the elastic field first in the keyboard order, even when its actions are docked right.
    internal static Grid FieldRow(FrameworkElement field, params Button[] actions)
    {
        var row = new Grid();
        row.ColumnDefinitions.Add(new());
        field.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(field);
        foreach (var action in actions)
        {
            Grid.SetColumn(action, row.ColumnDefinitions.Count);
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            action.Margin = new Thickness(8, 3, 0, 3);
            action.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(action);
        }
        return row;
    }

    private static TextBlock Feedback(Ui ui)
    {
        var message = ui.Label("", 13, muted: true);
        message.Margin = new Thickness(0);
        var empty = new Trigger { Property = TextBlock.TextProperty, Value = "" };
        empty.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        message.Style = new Style(typeof(TextBlock)) { Triggers = { empty } };
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        return message;
    }

    private StackPanel AccountSettings(Ui ui)
    {
        var body = new StackPanel();
        var check = ui.Button("检查所有连接", async (_, _) => await CheckServicesAsync());
        var client = ui.Input(trakt.ClientId ?? "");
        var result = Feedback(ui);
        var save = ui.Button("保存", (_, _) =>
        {
            try
            {
                SaveClient(client.Text);
                result.Foreground = ui.Success;
                result.Text = "已保存 Client ID。";
            }
            catch (Exception error)
            {
                result.Foreground = ui.Danger;
                result.Text = error.Message;
                client.Focus();
            }
        });
        AutomationProperties.SetName(save, "保存 Trakt Client ID");
        client.TextChanged += (_, _) => result.Text = "";
        var disconnect = ui.Button("断开授权", async (_, _) =>
        {
            if (authorizing || mcpSignIns.Count != 0 || !ui.Confirm(panel, "断开 Trakt 授权？",
                "将停止当前跨平台任务。已保存的记录会留在本机，重新登录后可恢复预览。", "断开授权", destructive: true)) return;
            authorizing = true;
            refreshAccounts?.Invoke();
            try
            {
                await watch.DetachAsync();
                await runner.AccountOperationAsync(() => { trakt.Disconnect(); return Task.FromResult(true); }, exit.Token);
            }
            catch (OperationCanceledException) when (exit.IsCancellationRequested) { return; }
            finally { authorizing = false; refreshAccounts?.Invoke(); }
            await CheckServicesAsync();
        });
        disconnect.Foreground = ui.Danger;
        foreach (string site in Sites)
        {
            var group = new StackPanel();
            var info = new StackPanel();
            info.Children.Add(ui.ServiceHeading(site));
            var label = ui.Label("尚未检查", 13, muted: true);
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            label.Margin = new Thickness(0, 0, 0, 4);
            info.Children.Add(label);
            var connect = ui.Button("登录 " + site, async (_, _) =>
            {
                if (site == "Trakt") await SignInAsync(client.Text);
                else await CheckMcpServiceAsync(site == "IMDb" ? RatingSite.Imdb : RatingSite.Douban, true);
            });
            serviceRows.Add(site, (label, connect));
            ShowService(site, store.GetJson<ServiceCheck>(ServiceKey(site)));
            connect.MinWidth = 104;
            group.Children.Add(site == "Trakt" ? FieldRow(info, disconnect, connect) : FieldRow(info, connect));
            if (site == "Trakt")
            {
                var field = ui.Label("Trakt Client ID");
                field.Margin = new Thickness(0, 12, 0, 0);
                group.Children.Add(field);
                AutomationProperties.SetName(client, field.Text);
                group.Children.Add(FieldRow(client, save));
                group.Children.Add(result);
                var copy = ui.Button("", (_, _) =>
                {
                    try
                    {
                        Clipboard.SetText(TraktClient.RedirectUri);
                        result.Foreground = ui.Success;
                        result.Text = "已复制回调地址。";
                    }
                    catch (System.Runtime.InteropServices.ExternalException)
                    {
                        result.Foreground = ui.Danger;
                        result.Text = "剪贴板正忙，请稍后重试。";
                    }
                });
                copy.Content = ui.Symbol("\uE8C8", 15);
                copy.ToolTip = "复制回调地址";
                AutomationProperties.SetName(copy, "复制 Trakt 回调地址");
                copy.Padding = new Thickness(7, 4, 7, 4);
                var redirect = ui.Label("回调地址  " + TraktClient.RedirectUri, 13, muted: true);
                var create = ui.Button("创建应用", (_, _) => TraktClient.OpenBrowser("https://developer.trakt.tv/docs/create-an-app"));
                group.Children.Add(FieldRow(redirect, copy, create));
            }
            body.Children.Add(ui.Card(group));
        }
        check.HorizontalAlignment = HorizontalAlignment.Right;
        check.Margin = new Thickness(0, 4, 0, 4);
        body.Children.Add(check);
        refreshAccounts = () =>
        {
            bool signingIn = authorizing || mcpSignIns.Count != 0;
            check.IsEnabled = !signingIn && !checking;
            check.Content = checking ? "正在检查…" : "检查所有连接";
            save.IsEnabled = client.IsEnabled = !signingIn;
            bool connected = trakt.IsAuthorized;
            disconnect.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            var traktButton = serviceRows["Trakt"].Login;
            traktButton.Content = connected ? "重新登录" : "登录 Trakt";
            AutomationProperties.SetName(traktButton, connected ? "重新登录 Trakt" : "登录 Trakt");
            traktButton.Background = connected ? ui.Surface : ui.Accent;
            traktButton.BorderBrush = connected ? ui.Border : ui.Accent;
            traktButton.Foreground = connected ? ui.Text : ui.OnAccent;
            traktButton.FontWeight = connected ? FontWeights.Normal : FontWeights.SemiBold;
            disconnect.IsEnabled = !signingIn && !checking;
            foreach (var row in serviceRows.Values) row.Login.IsEnabled = !signingIn;
        };
        refreshAccounts();
        return body;
    }

    private StackPanel RecentSettings(Ui ui, CheckBox live)
    {
        var page = new StackPanel();
        var report = new StackPanel();
        var scan = ui.Button("", primary: true);
        void UpdateAction() => scan.Content = !scan.IsEnabled ? "正在检查…" : live.IsChecked == true ? "立即同步" : "立即预览";
        UpdateAction();
        live.Click += (_, _) => UpdateAction();
        scanStatus = ui.Label(lastScanMessage ?? "爆米花 ↔ Trakt", muted: true);
        AutomationProperties.SetLiveSetting(scanStatus, AutomationLiveSetting.Polite);
        scan.Click += async (_, _) =>
        {
            scan.IsEnabled = false;
            scan.Content = "正在检查…";
            try { await ScanAsync(true); }
            finally { scan.IsEnabled = true; UpdateAction(); }
        };
        report.Children.Add(FieldRow(scanStatus, scan));
        report.Children.Add(ui.Label("最近一次手动同步", 16));
        previewText = ui.Input("", multi: true);
        AutomationProperties.SetName(previewText, "最近一次手动同步的逐条结果");
        previewText.IsReadOnly = true;
        previewText.MaxHeight = 158;
        previewText.Background = ui.Canvas;
        report.Children.Add(previewText);
        page.Children.Add(ui.Card(report));

        var schedule = new StackPanel();
        var scheduled = new CheckBox { Content = "启用定时同步", IsChecked = store.Get("scan_enabled") != "0" };
        scheduled.SetResourceReference(FrameworkElement.StyleProperty, "Switch");
        scheduled.Click += (_, _) =>
        {
            store.Set("scan_enabled", scheduled.IsChecked == true ? "1" : "0");
            ResetScanTimer();
        };
        schedule.Children.Add(scheduled);
        var interval = ui.Input(scanMinutes.ToString(CultureInfo.InvariantCulture));
        interval.Width = 104;
        interval.Margin = new Thickness(0, 4, 0, 4);
        AutomationProperties.SetName(interval, "自动检查间隔（分钟）");
        var intervalStatus = Feedback(ui);
        var time = new DockPanel();
        DockPanel.SetDock(interval, Dock.Right);
        time.Children.Add(interval);
        var caption = ui.Label("自动检查间隔（分钟）", muted: true);
        caption.VerticalAlignment = VerticalAlignment.Center;
        time.Children.Add(caption);
        var saveInterval = ui.Button("保存", (_, _) =>
        {
            if (!ScanSchedule.TryMinutes(interval.Text, out int value))
            {
                intervalStatus.Foreground = ui.Danger;
                intervalStatus.Text = "请输入大于 0 的整数。";
                interval.Focus();
                return;
            }
            store.Set(ScanSchedule.IntervalKey, value.ToString(CultureInfo.InvariantCulture));
            scanMinutes = value;
            interval.Text = value.ToString(CultureInfo.InvariantCulture);
            ResetScanTimer();
            intervalStatus.Foreground = ui.Success;
            intervalStatus.Text = $"已保存检查间隔 {value} 分钟。";
        });
        AutomationProperties.SetName(saveInterval, "保存检查间隔");
        interval.TextChanged += (_, _) => intervalStatus.Text = "";
        schedule.Children.Add(FieldRow(time, saveInterval));
        schedule.Children.Add(intervalStatus);
        page.Children.Add(ui.Card(schedule));

        var source = new StackPanel();
        source.Children.Add(ui.Label("爆米花客户端路径（可选）", 16));
        var exe = sourcePath = ui.Input(store.Get("bmh_exe") ?? "");
        AutomationProperties.SetName(exe, "爆米花客户端路径");
        var feedback = Feedback(ui);
        exe.TextChanged += (_, _) => feedback.Text = "";
        var browse = ui.Button("浏览…", (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择爆米花客户端", Filter = "爆米花客户端|BaoMiHua.exe", CheckFileExists = true
            };
            if (picker.ShowDialog(panel) == true) exe.Text = picker.FileName;
        });
        var savePath = ui.Button("保存", (_, _) =>
        {
            var path = exe.Text.Trim().Trim('"');
            if (path.Length > 0 && (!File.Exists(path) || !Path.GetFileName(path).Equals("BaoMiHua.exe", StringComparison.OrdinalIgnoreCase)))
            {
                feedback.Foreground = ui.Danger;
                feedback.Text = "请使用「浏览」选择本机的 BaoMiHua.exe。";
                exe.Focus();
                return;
            }
            store.Set("bmh_exe", path.Length == 0 ? null : path);
            exe.Text = path;
            feedback.Foreground = ui.Success;
            feedback.Text = path.Length == 0 ? "已恢复自动查找。" : "已保存客户端路径。";
        });
        AutomationProperties.SetName(savePath, "保存客户端路径");
        source.Children.Add(FieldRow(exe, browse, savePath));
        source.Children.Add(feedback);
        page.Children.Add(ui.Card(source));
        return page;
    }

    private StackPanel MatchSettings(Ui ui, CheckBox live)
    {
        var page = new StackPanel();
        var form = new StackPanel();
        var list = unmatched = new ListBox { DisplayMemberPath = nameof(RecentItem.Display), MaxHeight = 112 };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, "待匹配的最近观看条目");
        bool deleted = false;
        var heading = ui.Label("选择作品", 17);
        var toggle = ui.Button("");
        var remove = ui.Button("删除");
        var bar = FieldRow(heading, toggle, remove);
        bar.Margin = new Thickness(0, 0, 0, 6);
        form.Children.Add(bar);
        form.Children.Add(list);
        var editor = new StackPanel();
        form.Children.Add(editor);
        var candidates = new ContentControl { Margin = new Thickness(0, 14, 0, 0) };
        editor.Children.Add(candidates);
        var field = ui.Label("Trakt 作品链接或数字 ID");
        field.Margin = new Thickness(0, 15, 0, 0);
        editor.Children.Add(field);
        var mapping = ui.Input();
        AutomationProperties.SetName(mapping, field.Text);
        editor.Children.Add(mapping);
        var hint = ui.Label("", 13, muted: true);
        editor.Children.Add(hint);
        var result = Feedback(ui);
        var save = ui.Button("", primary: true);
        void UpdateAction() => save.Content = !save.IsEnabled ? "正在核对…" :
            live.IsChecked == true ? "保存匹配并同步" : "保存匹配并预览";
        UpdateAction();
        live.Click += (_, _) => UpdateAction();
        form.Children.Add(FieldRow(result, save));
        var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 56, 0, 0) };
        var check = ui.Symbol("\uE73E", 34);
        check.HorizontalAlignment = HorizontalAlignment.Center;
        check.Foreground = ui.Success;
        check.Margin = new Thickness(0, 0, 0, 10);
        empty.Children.Add(check);
        empty.Children.Add(ui.Label("没有待匹配的条目", 17));
        var recent = ui.Button("查看最近观看", (_, _) => pages!.SelectedIndex = (int)SettingsPage.Recent);
        recent.Margin = new Thickness(0, 10, 0, 0);
        empty.Children.Add(recent);
        form.Children.Add(empty);
        page.Children.Add(ui.Card(form));
        string? selectedKey = null;
        void SelectItem()
        {
            var item = list.SelectedItem as RecentItem;
            string? editableKey = deleted ? null : item?.Key;
            if (selectedKey == editableKey) return;
            selectedKey = editableKey;
            candidates.Content = null;
            mapping.Clear();
            result.Text = "";
            if (item is null || deleted) return;
            list.ScrollIntoView(item);
            hint.Text = item.IsEpisode ? "剧集缺少季号时，请选择对应季，或粘贴该季的 Trakt 链接。" : "选择候选或填写 Trakt 电影链接。";
            candidates.Content = new MatchPicker(ui, RatingSite.Trakt, mapping, item.Title,
                (query, token) => trakt.RecentChoicesAsync(item, query, token),
                (choice, token) => trakt.MatchSeasonsAsync(TraktSearch.For(item), choice.ShowId!.Value, choice.Title, token));
        }
        bool refreshing = false;
        refreshMatches = key =>
        {
            var pending = runner.Mappings.Read();
            var removed = runner.Mappings.Read(deleted: true);
            if (removed.Length == 0 || key is not null) deleted = false;
            key ??= (list.SelectedItem as RecentItem)?.Key;
            var items = (deleted ? removed : pending).Select(match => match.Item).ToArray();
            refreshing = true;
            list.ItemsSource = items;
            list.SelectedItem = items.FirstOrDefault(i => i.Key == key) ?? items.FirstOrDefault();
            refreshing = false;
            var tab = (TabItem)pages!.Items[(int)SettingsPage.Matches];
            tab.Header = pending.Length > 0 ? $"待匹配条目  {pending.Length}" : "待匹配条目";
            heading.Text = deleted ? "已删除" : "选择作品";
            toggle.Content = deleted ? "返回待匹配" : $"已删除  {removed.Length}";
            toggle.Visibility = removed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            remove.Content = deleted ? "恢复" : "删除";
            remove.Foreground = deleted ? ui.Text : ui.Danger;
            bar.Visibility = items.Length > 0 || removed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            heading.Visibility = list.Visibility = remove.Visibility = items.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            editor.Visibility = save.Visibility = items.Length > 0 && !deleted ? Visibility.Visible : Visibility.Collapsed;
            SelectItem();
        };
        list.SelectionChanged += (_, _) => { if (!refreshing) SelectItem(); };
        toggle.Click += (_, _) => { deleted = !deleted; RefreshPendingMatches(); };
        remove.Click += (_, _) =>
        {
            if (list.SelectedItem is not RecentItem item) return;
            bool deleting = !deleted;
            if (deleting && !ui.Confirm(panel, "删除待匹配条目？",
                $"「{item.Display}」将移到「已删除」，再次扫描时不再提醒。爆米花和 Trakt 的记录会保留。",
                "删除", destructive: true)) return;
            if (runner.IsBusy)
            {
                result.Foreground = ui.Warning;
                result.Text = "正在核对记录，请稍后再试。";
                return;
            }
            runner.Mappings.SetDeleted(item.Key, deleting);
            RefreshPendingMatches(deleting ? null : item.Key);
        };
        mapping.TextChanged += (_, _) => result.Text = "";
        save.Click += async (_, _) =>
        {
            result.Foreground = ui.Danger;
            if (list.SelectedItem is not RecentItem item ||
                !TryTraktMapping(mapping.Text, item.IsEpisode, out var id, out var season))
            {
                result.Text = "请选择作品，并填写对应类型的 Trakt 链接或数字 ID。";
                mapping.Focus();
                return;
            }
            try
            {
                bool liveAtStart = runner.Live;
                save.IsEnabled = list.IsEnabled = editor.IsEnabled = bar.IsEnabled = false;
                UpdateAction();
                if (!await runner.SaveMappingAsync(item, id, season, exit.Token))
                {
                    result.Text = "未能匹配到当前作品，请核对链接。";
                    return;
                }
                mapping.Clear();
                RefreshPendingMatches();
                result.Foreground = ui.Success;
                result.Text = $"已保存「{item.Display}」的匹配。";
                if (liveAtStart == runner.Live) await ScanAsync(true);
            }
            catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
            catch (Exception error)
            {
                result.Foreground = ui.Danger;
                result.Text = $"暂时无法验证条目。{error.Message}";
            }
            finally
            {
                save.IsEnabled = list.IsEnabled = editor.IsEnabled = bar.IsEnabled = true;
                UpdateAction();
            }
        };
        return page;
    }

    private void ShowAbout() => CreateAboutWindow().Show();

    internal static Window CreateAboutWindow()
    {
        var ui = new Ui();
        var body = ui.Body();
        var logo = ui.ServiceIcon("BmhTrakt", 56);
        logo.Margin = new Thickness(0, 0, 0, 10);
        body.Children.Add(logo);
        var name = ui.Label("爆米花同步", 23);
        name.TextAlignment = TextAlignment.Center;
        body.Children.Add(name);
        var version = ui.Label($"BmhTrakt   ·   {RunningVersion}", muted: true);
        version.TextAlignment = TextAlignment.Center;
        body.Children.Add(version);
        var project = ui.Button("项目主页与版本下载", (_, _) => TraktClient.OpenBrowser(UpdateRepository));
        project.HorizontalAlignment = HorizontalAlignment.Center;
        project.Margin = new Thickness(0, 10, 0, 18);
        body.Children.Add(project);
        var notice = ui.Label("BmhTrakt uses Trakt but is not endorsed or certified by Trakt.", 13, muted: true);
        var copyright = ui.Label("© 2026 EvanStrange27 · 原创部分保留所有权利。", 13, muted: true);
        notice.TextAlignment = copyright.TextAlignment = TextAlignment.Center;
        body.Children.Add(notice);
        body.Children.Add(copyright);
        return ui.Window("关于爆米花同步", 465, 425, body);
    }

    private void RefreshPreview()
    {
        RefreshPendingMatches();
        if (previewText is null) return;
        var report = runner.LastManual;
        previewText.Text = report is null ? "尚无手动同步记录。" : string.Join(Environment.NewLine,
            new[] { $"{report.At.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {report.Message}" }.Concat(report.Lines));
    }

    private void ShowMatches(string? key = null)
    {
        ShowPanel(true, SettingsPage.Matches);
        RefreshPendingMatches(key);
        unmatched?.BringIntoView();
        unmatched?.Focus();
    }

    private void RefreshPendingMatches(string? key = null) => refreshMatches?.Invoke(key);

    private static bool TryTraktMapping(string text, bool episode, out string id, out int? season)
    {
        id = text.Trim();
        season = null;
        if (int.TryParse(id, out var numeric) && numeric > 0) return true;
        if (!Uri.TryCreate(id, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.IdnHost is not ("trakt.tv" or "app.trakt.tv" or "www.trakt.tv")) return false;
        var match = Regex.Match(uri.AbsolutePath, episode ? @"^/shows/([a-zA-Z0-9-]+)(?:/seasons/(\d+))?/?$" : @"^/movies/([a-zA-Z0-9-]+)/?$");
        if (!match.Success) return false;
        id = match.Groups[1].Value;
        if (episode && int.TryParse(match.Groups[2].Value, out var number)) season = number;
        return true;
    }

    private void SaveClient(string value)
    {
        var id = value.Trim();
        if (id.Length == 0 || !Regex.IsMatch(id, "^[A-Za-z0-9_-]+$"))
            throw new InvalidOperationException("请输入有效的 Trakt Client ID。");
        trakt.SetClientId(id);
    }

    private async Task SignInAsync(string id)
    {
        if (authorizing || mcpSignIns.Count != 0) return;
        authorizing = true;
        refreshAccounts?.Invoke();
        try
        {
            SaveClient(id);
            await watch.SignInAsync(RatingSite.Trakt, async () =>
            {
                if (serviceRows.TryGetValue("Trakt", out var row)) row.Label.Text = "请在浏览器中完成授权。";
                var account = await runner.AccountOperationAsync(() => trakt.AuthorizeAsync(exit.Token), exit.Token);
                SaveService("Trakt", new("可达", "已授权 · " + account, DateTimeOffset.Now));
                if (runner.Live && store.GetJson<SyncIncident>("notice_incident:trakt")?.Problem == SyncHealth.AuthorizationRequired)
                    ObserveIncident("trakt", SyncHealth.Healthy);
            });
        }
        catch (Exception error) when (!exit.IsCancellationRequested)
        {
            if (serviceRows.TryGetValue("Trakt", out var row))
                row.Label.Text = error is OperationCanceledException ? "授权超时，可重新打开登录。" :
                    TraktHttpHandler.ConnectionProblem(error) ?? error.Message;
        }
        finally { authorizing = false; refreshAccounts?.Invoke(); }
    }

    private async Task CheckServicesAsync()
    {
        if (checking || authorizing) return;
        checking = true;
        refreshAccounts?.Invoke();
        try { await Task.WhenAll(Enumerable.Range(0, Sites.Length).Select(CheckServiceAsync)); }
        finally { checking = false; refreshAccounts?.Invoke(); }
    }

    private async Task CheckServiceAsync(int site)
    {
        if (site != 0)
        {
            await CheckMcpServiceAsync(site == 1 ? RatingSite.Imdb : RatingSite.Douban, false);
            return;
        }
        var name = Sites[site];
        var checkedAt = DateTimeOffset.Now;
        string network;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, "https://api.trakt.tv/");
            request.Headers.UserAgent.ParseAdd(TraktClient.UserAgent);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, exit.Token);
            network = (int)response.StatusCode switch
            {
                >= 500 => $"服务异常 (HTTP {(int)response.StatusCode})",
                403 or 429 => $"可达，网站限制访问 (HTTP {(int)response.StatusCode})",
                _ => "可达"
            };
        }
        catch (Exception e) when (!exit.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        { network = TraktHttpHandler.ConnectionProblem(e) ?? "连接失败"; }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { return; }

        var login = "未授权";
        if (trakt.IsAuthorized)
        {
            try
            {
                var account = await runner.AccountOperationAsync(() => trakt.CheckAccountAsync(exit.Token), exit.Token);
                login = "已授权 · " + account;
                network = "可达";
            }
            catch (Exception e) when (!exit.IsCancellationRequested)
            {
                network = TraktHttpHandler.ConnectionProblem(e) ?? network;
                login = e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.BadRequest } ? "授权需更新" : "授权暂未验证";
                if (runner.Live && e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
                    ObserveIncident("trakt", SyncHealth.AuthorizationRequired);
            }
            catch (OperationCanceledException) when (exit.IsCancellationRequested) { return; }
        }
        SaveService(name, new(network, login, checkedAt));
    }

    private async Task CheckMcpServiceAsync(RatingSite site, bool interactive)
    {
        if (mcpSignIns.Contains(site) || interactive && (authorizing || mcpSignIns.Count != 0)) return;
        if (interactive) { mcpSignIns.Add(site); refreshAccounts?.Invoke(); }
        var gate = McpGate(site);
        if (serviceRows.TryGetValue(site.Name(), out var row))
            row.Label.Text = interactive ? "正在打开登录窗口…" : "正在检查账号…";
        async Task LoginAsync()
        {
            await gate.WaitAsync(exit.Token);
            try
            {
                bool imported = await McpProcess.SignInAsync(site, () => new Ui().Confirm(panel, "导入 IMDb 登录会话？",
                    "请先在独立的 Edge 窗口登录 IMDb，然后回到这里导入会话。", "导入会话"), exit.Token);
                if (imported && site == RatingSite.Imdb) WakeImdbChecks();
            }
            finally { gate.Release(); }
        }
        try
        {
            if (interactive) await watch.SignInAsync(site, LoginAsync);
            bool verified = interactive && watch.View is not null;
            await gate.WaitAsync(exit.Token);
            try
            {
                await using var process = await McpProcess.OpenAsync(site, exit.Token);
                SaveService(site.Name(), await new McpRatings(site, process.Client).AccountAsync(exit.Token, verified));
            }
            finally { gate.Release(); }
        }
        catch (Exception error) when (!exit.IsCancellationRequested)
        {
            SaveService(site.Name(), new(error is TimeoutException ? "连接超时" : error.Message, "登录状态待验证", DateTimeOffset.Now));
        }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
        finally
        {
            if (interactive) { mcpSignIns.Remove(site); refreshAccounts?.Invoke(); }
        }
    }

    private static string ServiceKey(string site) => (site == "Trakt" ? "service:" : "mcp-service:") + site;

    private void SaveService(string site, ServiceCheck state)
    {
        store.SetJson(ServiceKey(site), state);
        ShowService(site, state);
    }

    private void ShowService(string site, ServiceCheck? state)
    {
        if (state is null || !serviceRows.TryGetValue(site, out var row)) return;
        var checkedAt = state.Checked == default ? "" : $"  ·  {state.Checked.ToLocalTime():MM-dd HH:mm}";
        bool loggedIn = state.Account == site + " 已登录" || state.Account == site + "已登录";
        if (site != "Trakt")
        {
            row.Login.Content = loggedIn ? "重新登录" : "登录 " + site;
            AutomationProperties.SetName(row.Login, (loggedIn ? "重新登录 " : "登录 ") + site);
        }
        string network = state.Network == "可达" ? "连接正常" : state.Network;
        row.Label.Text = $"{(loggedIn ? "已登录" : state.Account)}  ·  {network}{checkedAt}";
    }
}
