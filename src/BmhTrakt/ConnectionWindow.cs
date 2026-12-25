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
    private readonly Dictionary<string, TextBlock> serviceLabels = new();
    private readonly SemaphoreSlim imdbMcpGate = new(1, 1);
    private readonly SemaphoreSlim doubanMcpGate = new(1, 1);
    private readonly HashSet<RatingSite> mcpSignIns = new();

    private SemaphoreSlim McpGate(RatingSite site) => site == RatingSite.Imdb ? imdbMcpGate : doubanMcpGate;
    private TextBlock? scanStatus;
    private TextBox? previewText;
    private ComboBox? unmatched;
    private TextBox? sourcePath;
    private Button? traktLoginButton;
    private bool checking;
    private bool authorizing;

    private void ShowPanel(bool statusOnly)
    {
        if (panel is not null)
        {
            panel.Activate();
            if (!statusOnly) _ = CheckServicesAsync();
            return;
        }
        var ui = new Ui();
        var body = ui.Body();
        body.Children.Add(ui.Label("同步与账号", 27));
        var controls = new StackPanel();
        var syncRow = ui.Row();
        syncRow.Children.Add(ui.Button("立即同步", async (_, _) => await ScanAsync(true), primary: true));
        syncRow.Children.Add(ui.Button("检查三个服务", async (_, _) => await CheckServicesAsync()));
        controls.Children.Add(syncRow);
        var liveToggle = new CheckBox { Content = "启用实际双向同步和评分通知", IsChecked = runner.Live,
            Foreground = ui.Text, Margin = new Thickness(0, 6, 0, 5) };
        liveToggle.Checked += (_, _) => { runner.Live = true; watch.ModeChanged(); WakeImdbChecks(); };
        liveToggle.Unchecked += (_, _) => { runner.Live = false; watch.ModeChanged(); };
        controls.Children.Add(liveToggle);
        scanStatus = ui.Label(lastScanMessage ?? "默认使用预览模式。", muted: true);
        controls.Children.Add(scanStatus);
        controls.Children.Add(ui.Label("最近一次手动同步", muted: true));
        previewText = ui.Input("", multi: true);
        AutomationProperties.SetName(previewText, "最近一次手动同步的逐条结果");
        previewText.IsReadOnly = true;
        previewText.MaxHeight = 195;
        previewText.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        controls.Children.Add(previewText);
        controls.Children.Add(ui.Label("待匹配条目", muted: true));
        unmatched = new ComboBox { DisplayMemberPath = "Display", MinHeight = 32, Margin = new Thickness(0, 3, 0, 7) };
        controls.Children.Add(unmatched);
        var mapping = ui.Input();
        mapping.ToolTip = "粘贴正确的 Trakt 电影、剧集或季条目链接，也可输入 Trakt 数字 ID。";
        controls.Children.Add(mapping);
        controls.Children.Add(ui.Button("保存条目映射", async (_, _) =>
        {
            if (unmatched.SelectedItem is not RecentItem item ||
                !TryTraktMapping(mapping.Text, item.IsEpisode, out var id, out var season))
            {
                UpdateStatus("请选择待匹配条目，并填写对应类型的 Trakt 链接或数字 ID。缺少季号时可填季条目链接。");
                return;
            }
            try
            {
                if (!await runner.SaveMappingAsync(item, id, season, exit.Token))
                {
                    UpdateStatus("这个链接未能匹配到当前条目。剧集可填写准确的季条目链接。");
                    return;
                }
                mapping.Clear();
                RefreshPendingMatches();
                await ScanAsync(true);
            }
            catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
            catch (Exception error) { UpdateStatus($"暂时无法验证条目。{error.Message}"); }
        }));
        body.Children.Add(ui.Card(controls));
        var settings = new StackPanel();
        var scheduled = new CheckBox { Content = "启用定时同步", IsChecked = store.Get("scan_enabled") != "0", Foreground = ui.Text };
        scheduled.Click += (_, _) =>
        {
            store.Set("scan_enabled", scheduled.IsChecked == true ? "1" : "0");
            ResetScanTimer();
        };
        settings.Children.Add(scheduled);
        settings.Children.Add(ui.Label("自动检查间隔（分钟）", muted: true));
        var interval = ui.Input(scanMinutes.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetName(interval, "自动检查间隔（分钟）");
        settings.Children.Add(interval);
        var intervalStatus = ui.Label("", muted: true);
        settings.Children.Add(ui.Button("保存检查间隔", (_, _) =>
        {
            if (!ScanSchedule.TryMinutes(interval.Text, out int value))
            {
                intervalStatus.Text = "请输入有效的正整数分钟。";
                return;
            }
            store.Set(ScanSchedule.IntervalKey, value.ToString(CultureInfo.InvariantCulture));
            scanMinutes = value;
            interval.Text = value.ToString(CultureInfo.InvariantCulture);
            ResetScanTimer();
            intervalStatus.Text = $"已保存检查间隔 {value} 分钟。";
        }));
        settings.Children.Add(intervalStatus);
        settings.Children.Add(ui.Label("爆米花客户端路径（可选）", muted: true));
        var exe = ui.Input(store.Get("bmh_exe") ?? "");
        sourcePath = exe;
        settings.Children.Add(exe);
        settings.Children.Add(ui.Button("保存客户端路径", (_, _) =>
        {
            var path = exe.Text.Trim().Trim('"');
            if (path.Length > 0 && (!File.Exists(path) || !Path.GetFileName(path).Equals("BaoMiHua.exe", StringComparison.OrdinalIgnoreCase)))
            {
                UpdateStatus("请选择本机的 BaoMiHua.exe。");
                return;
            }
            store.Set("bmh_exe", path.Length == 0 ? null : path);
            UpdateStatus("已保存客户端路径。");
        }));
        body.Children.Add(ui.Card(settings));
        var sites = new StackPanel();
        for (int i = 0; i < Sites.Length; i++)
        {
            int site = i;
            var service = Sites[i];
            sites.Children.Add(ui.ServiceHeading(service));
            var label = ui.Label("尚未检查", muted: true);
            serviceLabels.Add(service, label);
            sites.Children.Add(label);
            ShowService(service, store.GetJson<ServiceCheck>(ServiceKey(service)));
            if (site == 0)
            {
                sites.Children.Add(ui.Label("Trakt Client ID", muted: true));
                var client = ui.Input(trakt.ClientId ?? "");
                sites.Children.Add(client);
                sites.Children.Add(ui.Label("Trakt 应用的回调地址 " + TraktClient.RedirectUri, muted: true));
                var row = ui.Row();
                row.Children.Add(ui.Button("保存 Client ID", (_, _) => SafeSite(service, () => SaveClient(client.Text))));
                traktLoginButton = ui.Button("登录 Trakt", async (_, _) => await SignInAsync(client.Text));
                row.Children.Add(traktLoginButton);
                row.Children.Add(ui.Button("断开授权", async (_, _) =>
                {
                    if (authorizing || mcpSignIns.Count != 0) return;
                    authorizing = true;
                    try
                    {
                        await watch.DetachAsync();
                        await runner.AccountOperationAsync(() => { trakt.Disconnect(); return Task.FromResult(true); }, exit.Token);
                    }
                    finally { authorizing = false; }
                    await CheckServicesAsync();
                }));
                row.Children.Add(ui.Button("创建应用", (_, _) => TraktClient.OpenBrowser("https://developer.trakt.tv/docs/create-an-app")));
                sites.Children.Add(row);
            }
            else
            {
                var target = site == 1 ? RatingSite.Imdb : RatingSite.Douban;
                sites.Children.Add(ui.Button("登录 " + service, async (_, _) => await CheckMcpServiceAsync(target, true)));
            }
        }
        body.Children.Add(ui.Card(sites));
        panel = ui.Window("爆米花同步 · 设置", 665, 800, body);
        panel.Closed += (_, _) =>
        {
            panel = null;
            scanStatus = null;
            previewText = null;
            unmatched = null;
            sourcePath = null;
            traktLoginButton = null;
            serviceLabels.Clear();
        };
        RefreshPreview();
        panel.Show();
        panel.Activate();
        if (!statusOnly) _ = CheckServicesAsync();
    }

    private void ShowAbout()
    {
        var ui = new Ui();
        var body = ui.Body();
        body.Children.Add(ui.Label("爆米花同步", 23));
        body.Children.Add(ui.Label("通过「最近观看」同步进度与个人评分。"));
        body.Children.Add(ui.Label("BmhTrakt uses Trakt but is not endorsed or certified by Trakt.", muted: true));
        body.Children.Add(ui.Label("© 2026 EvanStrange27 · 原创部分保留所有权利。", muted: true));
        body.Children.Add(ui.Button("项目主页与版本下载", (_, _) => TraktClient.OpenBrowser(UpdateRepository)));
        ui.Window("关于爆米花同步", 465, 400, body).Show();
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
        ShowPanel(true);
        RefreshPendingMatches(key);
        unmatched?.BringIntoView();
        unmatched?.Focus();
    }

    private void RefreshPendingMatches(string? key = null)
    {
        if (unmatched is null) return;
        key ??= (unmatched.SelectedItem as RecentItem)?.Key;
        var items = runner.Mappings.Read().Select(match => match.Item).ToArray();
        unmatched.ItemsSource = items;
        unmatched.SelectedItem = items.FirstOrDefault(item => item.Key == key) ?? items.FirstOrDefault();
    }

    private static bool TryTraktMapping(string text, bool episode, out string id, out int? season)
    {
        id = text.Trim();
        season = null;
        if (int.TryParse(id, out var numeric) && numeric > 0) return true;
        if (!Uri.TryCreate(id, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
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
        UpdateStatus("已保存 Trakt Client ID。");
    }

    private void SafeSite(string site, Action action)
    {
        try { action(); }
        catch (Exception error)
        {
            if (serviceLabels.TryGetValue(site, out var label)) label.Text = error.Message;
        }
    }

    private async Task SignInAsync(string id)
    {
        if (authorizing || mcpSignIns.Count != 0) return;
        authorizing = true;
        try
        {
            SaveClient(id);
            await watch.SignInAsync(RatingSite.Trakt, async () =>
            {
                if (serviceLabels.TryGetValue("Trakt", out var label)) label.Text = "请在浏览器中完成授权。";
                var account = await runner.AccountOperationAsync(() => trakt.AuthorizeAsync(exit.Token), exit.Token);
                SaveService("Trakt", new("可达", "已授权 · " + account, DateTimeOffset.Now));
                if (runner.Live && store.GetJson<SyncIncident>("notice_incident:trakt")?.Problem == SyncHealth.AuthorizationRequired)
                    ObserveIncident("trakt", SyncHealth.Healthy);
            });
        }
        catch (Exception error) when (!exit.IsCancellationRequested)
        {
            if (serviceLabels.TryGetValue("Trakt", out var label))
                label.Text = error is OperationCanceledException ? "授权超时，可重新打开登录。" :
                    TraktHttpHandler.ConnectionProblem(error) ?? error.Message;
        }
        finally { authorizing = false; }
    }

    private async Task CheckServicesAsync()
    {
        if (checking || authorizing) return;
        checking = true;
        try { await Task.WhenAll(Enumerable.Range(0, Sites.Length).Select(CheckServiceAsync)); }
        finally { checking = false; }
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
        if (interactive) mcpSignIns.Add(site);
        var gate = McpGate(site);
        if (serviceLabels.TryGetValue(site.Name(), out var label))
            label.Text = interactive ? "正在打开独立浏览器登录…" : "正在检查 MCP 账号…";
        async Task LoginAsync()
        {
            await gate.WaitAsync(exit.Token);
            try
            {
                bool imported = await McpProcess.SignInAsync(site, () => MessageBox.Show(
                    "在独立的 Edge 窗口登录 IMDb。登录成功后返回此处导入会话。",
                    "IMDb 登录", MessageBoxButton.OKCancel, MessageBoxImage.Information) == MessageBoxResult.OK, exit.Token);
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
            if (interactive) mcpSignIns.Remove(site);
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
        if (state is not null && serviceLabels.TryGetValue(site, out var label))
        {
            var checkedAt = state.Checked == default ? "" : $" · {state.Checked.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture)}";
            label.Text = $"{state.Network} · {state.Account}{checkedAt}";
        }
    }
}
