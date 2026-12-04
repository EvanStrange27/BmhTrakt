using System;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Forms = System.Windows.Forms;
using Window = System.Windows.Window;

namespace BmhTrakt;

internal sealed record PageReply(string State, string? Value = null);

// The same private WebView handles the site's login, form and read-back. It only
// shows a window when the user needs to sign in, verify access or choose a title.
internal sealed class SiteBrowser : IDisposable
{
    private readonly Forms.Form form = new() { StartPosition = Forms.FormStartPosition.CenterScreen,
        ClientSize = new Size(920, 695), MinimumSize = new Size(560, 400), AutoScaleMode = Forms.AutoScaleMode.Dpi };
    private readonly WebView2 view = new() { Dock = Forms.DockStyle.Fill };
    private readonly Forms.Label instruction = new() { AutoSize = true, Anchor = Forms.AnchorStyles.Left };
    private readonly Forms.Label address = new() { AutoSize = true, ForeColor = Color.DimGray, Anchor = Forms.AnchorStyles.Left };
    private readonly Forms.Button accept = new() { AutoSize = true, Padding = new(7, 4, 7, 4) };
    private readonly RatingSite site;
    private readonly string script;
    private readonly Window? owner;
    private TaskCompletionSource<string?>? interaction;
    private Func<string, bool>? canAccept;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal CoreWebView2 Core => view.CoreWebView2;
    public string Url => Core.Source;
    internal SiteBrowser SameProfile() => new(site, profile: view.CreationProperties.UserDataFolder);

    public SiteBrowser(RatingSite site, Window? owner = null, string? profile = null)
    {
        this.site = site;
        this.owner = owner;
        using var reader = new StreamReader(typeof(SiteBrowser).Assembly.GetManifestResourceStream(
            $"BmhTrakt.Ratings.{site}.js")!);
        script = reader.ReadToEnd();
        form.Text = "爆米花同步 · " + site.Name();
        form.Font = new Font("Microsoft YaHei UI", 10);
        view.CreationProperties = new() { UserDataFolder = profile ?? Path.Combine(LocalStore.AppData, "WebProfiles", site.ToString()) };
        var header = new Forms.TableLayoutPanel { Dock = Forms.DockStyle.Top, AutoSize = true, ColumnCount = 4,
            RowCount = 2, Padding = new Forms.Padding(10, 8, 10, 8) };
        header.ColumnStyles.Add(new(Forms.SizeType.Percent, 100));
        header.ColumnStyles.Add(new(Forms.SizeType.AutoSize));
        header.ColumnStyles.Add(new(Forms.SizeType.AutoSize));
        header.ColumnStyles.Add(new(Forms.SizeType.AutoSize));
        header.Controls.Add(instruction, 0, 0);
        header.Controls.Add(address, 0, 1);
        var back = new Forms.Button { Text = "返回", AutoSize = true, Padding = new(7, 4, 7, 4) };
        back.Click += (_, _) => { if (Core.CanGoBack) Core.GoBack(); };
        header.Controls.Add(back, 1, 0);
        header.SetRowSpan(back, 2);
        header.Controls.Add(accept, 2, 0);
        header.SetRowSpan(accept, 2);
        var cancel = new Forms.Button { Text = "稍后", AutoSize = true, Padding = new(7, 4, 7, 4) };
        header.Controls.Add(cancel, 3, 0);
        header.SetRowSpan(cancel, 2);
        form.Controls.Add(view);
        form.Controls.Add(header);
        accept.Click += (_, _) => { if (canAccept?.Invoke(Url) != false) interaction?.TrySetResult(Url); };
        cancel.Click += (_, _) => interaction?.TrySetResult(null);
        form.FormClosing += (_, e) =>
        {
            if (interaction is null) return;
            e.Cancel = true;
            interaction.TrySetResult(null);
        };
        _ = form.Handle;
        _ = view.Handle;
    }

    public async Task StartAsync(CancellationToken stop)
    {
        await view.EnsureCoreWebView2Async().WaitAsync(stop);
        Configure(Core);
        Core.SourceChanged += (_, _) =>
        {
            if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri)) return;
            address.Text = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.Unescaped);
            accept.Enabled = canAccept?.Invoke(Url) != false;
        };
    }

    private void Configure(CoreWebView2 core)
    {
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            if (args.Uri != "about:blank" && !IsWebUrl(args.Uri)) args.Cancel = true;
        };
        core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        core.NewWindowRequested += OpenPopup;
    }

    private async void OpenPopup(object? sender, CoreWebView2NewWindowRequestedEventArgs args)
    {
        args.Handled = true;
        if (!form.Visible || !args.IsUserInitiated) return;
        if (canAccept is not null && IsWebUrl(args.Uri))
        {
            Core.Navigate(args.Uri);
            return;
        }
        if (args.Uri is not ("" or "about:blank") && !IsWebUrl(args.Uri)) return;
        // A sign-in provider can rely on window.opener to finish authorization.
        using var deferral = args.GetDeferral();
        var popup = new Forms.Form { Text = form.Text, ClientSize = new Size(660, 650),
            StartPosition = Forms.FormStartPosition.CenterParent };
        var content = new WebView2 { Dock = Forms.DockStyle.Fill };
        popup.Controls.Add(content);
        form.AddOwnedForm(popup);
        _ = popup.Handle;
        _ = content.Handle;
        try
        {
            await content.EnsureCoreWebView2Async(Core.Environment);
            if (!form.Visible || popup.IsDisposed) { popup.Dispose(); return; }
            var child = content.CoreWebView2;
            Configure(child);
            child.SourceChanged += (_, _) =>
            {
                if (Uri.TryCreate(child.Source, UriKind.Absolute, out var uri)) popup.Text = site.Name() + " · " + uri.Host;
            };
            child.WindowCloseRequested += (_, _) => popup.Close();
            args.NewWindow = child;
            popup.Show(form);
        }
        catch (Exception)
        {
            popup.Dispose();
            if (!form.IsDisposed) instruction.Text = "未能打开登录窗口，请重新选择登录方式。";
        }
    }

    private static bool IsWebUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo.Length == 0;

    public async Task VisitAsync(string url, CancellationToken stop, bool readWhileLoading = false)
    {
        stop.ThrowIfCancellationRequested();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigation = null;
        void Start(object? _, CoreWebView2NavigationStartingEventArgs args) => navigation = args.NavigationId;
        void Content(object? _, CoreWebView2ContentLoadingEventArgs args)
        {
            if (args.NavigationId == navigation && !args.IsErrorPage) ready.TrySetResult();
        }
        void Finish(object? _, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigation || args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
            if (!args.IsSuccess && args.HttpStatusCode == 0)
                ready.TrySetException(new IOException($"{site.Name()} 连接失败（{args.WebErrorStatus}）。"));
            else ready.TrySetResult();
        }
        Core.NavigationStarting += Start;
        if (readWhileLoading) Core.ContentLoading += Content;
        Core.NavigationCompleted += Finish;
        try
        {
            if (Url == url) Core.Reload(); else Core.Navigate(url);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), stop);
        }
        finally
        {
            Core.NavigationStarting -= Start;
            if (readWhileLoading) Core.ContentLoading -= Content;
            Core.NavigationCompleted -= Finish;
        }
    }

    public async Task<PageReply> ReadAsync(string operation, CancellationToken stop, string? target = null,
        int stars = 0, string comment = "", string? expectedImdb = null)
    {
        stop.ThrowIfCancellationRequested();
        if (target is not null && !(site == RatingSite.Imdb && operation is "personal" or "list") && site.Subject(Url) != target)
            return await ReadAsync("account", stop) switch
            {
                { State: "signedOut" } => new("login"),
                { State: "challenge" } => new("challenge"),
                _ => new("wait")
            };
        var request = JsonSerializer.Serialize(new { operation, target, stars, comment, expectedImdb }, Json);
        var json = await Core.ExecuteScriptAsync("(" + script + ")(" + request + ")").WaitAsync(stop);
        return JsonSerializer.Deserialize<PageReply>(json, Json) ?? new("wait");
    }

    public async Task<PageReply> UntilReadyAsync(Func<Task<PageReply>> read, CancellationToken stop, int seconds = 12)
    {
        var end = Environment.TickCount64 + seconds * 1000L;
        PageReply reply;
        do
        {
            reply = await read();
            if (reply.State != "wait") return reply;
            await Task.Delay(300, stop);
        } while (Environment.TickCount64 < end);
        return reply;
    }

    public async Task<string?> AskAsync(string message, string button, Func<string, bool>? allow, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        instruction.Text = message;
        accept.Text = button;
        canAccept = allow;
        accept.Enabled = allow?.Invoke(Url) != false;
        interaction = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (owner is { IsVisible: true })
                form.Show(new WindowOwner(new WindowInteropHelper(owner).Handle));
            else form.Show();
            form.Activate();
            return await interaction.Task.WaitAsync(stop);
        }
        finally
        {
            foreach (var popup in form.OwnedForms) popup.Dispose();
            form.Hide();
            interaction = null;
            canAccept = null;
        }
    }

    private sealed record WindowOwner(IntPtr Handle) : Forms.IWin32Window;
    public void Dispose() => form.Dispose();
}
