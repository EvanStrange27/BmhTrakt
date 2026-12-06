using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Forms = System.Windows.Forms;

namespace BmhTrakt;

internal sealed record AudienceScore(decimal? Value, int? EpisodeCount = null);

// Public pages use a separate hidden profile. Personal ratings continue through MCP.
internal sealed class AudienceBrowser : IDisposable
{
    private sealed record PageReply(string State, string? Value = null, int? Count = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Forms.Form form = new() { ClientSize = new(900, 640) };
    private readonly WebView2 view = new() { Dock = Forms.DockStyle.Fill };
    private readonly RatingSite site;
    private readonly string script;
    internal CoreWebView2 Core => view.CoreWebView2;

    public AudienceBrowser(RatingSite site, string? profile = null)
    {
        this.site = site;
        using var reader = new StreamReader(typeof(AudienceBrowser).Assembly.GetManifestResourceStream(
            $"BmhTrakt.AudienceRatings.{site}.js")!);
        script = reader.ReadToEnd();
        view.CreationProperties = new() { UserDataFolder = profile ?? Path.Combine(LocalStore.AppData, "AudienceWebView") };
        form.Controls.Add(view);
        _ = form.Handle;
        _ = view.Handle;
    }

    public async Task StartAsync(CancellationToken stop)
    {
        await view.EnsureCoreWebView2Async().WaitAsync(stop);
        Core.Settings.AreHostObjectsAllowed = false;
        Core.Settings.IsWebMessageEnabled = false;
        Core.Settings.IsGeneralAutofillEnabled = false;
        Core.Settings.IsPasswordAutosaveEnabled = false;
        Core.NewWindowRequested += (_, args) => args.Handled = true;
        Core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
        Core.NavigationStarting += (_, args) =>
        {
            if (args.Uri != "about:blank" && !IsSiteUrl(args.Uri) && !IsDoubanVerification(args.Uri)) args.Cancel = true;
        };
    }

    public static async Task<AudienceScore?> ReadTargetAsync(AudienceTarget target, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(target.IsImdbSeason ? 120 : 35));
        timeout.Token.ThrowIfCancellationRequested();
        using var browser = new AudienceBrowser(target.Site);
        await browser.StartAsync(timeout.Token);
        return await browser.ReadAsync(target.Url, target.IsImdbSeason, timeout.Token);
    }

    public async Task<AudienceScore?> ReadAsync(string target, bool season, CancellationToken stop)
    {
        if (!IsSiteUrl(target) || (season ? site != RatingSite.Imdb : target != site.Subject(target))) return null;
        await VisitAsync(target, stop);
        string operation = season ? "seasonAudience" : "audience";
        int previousCount = 0;
        while (true)
        {
            var page = await ReadPageAsync(operation, target, previousCount, stop);
            if (page.State != "more") return page.State switch
            {
                "unrated" => new(null, page.Count),
                "rated" when decimal.TryParse(page.Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                    out var value) && value is >= 1 and <= 10 => new(value, page.Count),
                _ => null
            };
            if (!season || page.Count is not int count || count <= previousCount ||
                (await EvaluateAsync("seasonMore", target, count, stop)).State != "advanced") return null;
            previousCount = count;
        }
    }

    private bool IsSiteUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (site == RatingSite.Imdb ? uri.IdnHost is "www.imdb.com" or "imdb.com" : uri.IdnHost == "movie.douban.com");

    private bool IsDoubanVerification(string url) => site == RatingSite.Douban &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost == "sec.douban.com";

    private async Task VisitAsync(string url, CancellationToken stop)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigation = null;
        void Start(object? _, CoreWebView2NavigationStartingEventArgs args) => navigation = args.NavigationId;
        void Loaded(object? _, CoreWebView2DOMContentLoadedEventArgs args)
        {
            if (args.NavigationId == navigation) ready.TrySetResult();
        }
        void Finish(object? _, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigation) return;
            if (!args.IsSuccess && args.HttpStatusCode == 0) ready.TrySetException(new IOException("评分页面加载失败。"));
            else ready.TrySetResult();
        }
        Core.NavigationStarting += Start;
        Core.DOMContentLoaded += Loaded;
        Core.NavigationCompleted += Finish;
        try
        {
            stop.ThrowIfCancellationRequested();
            if (Core.Source == url) Core.Reload(); else Core.Navigate(url);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), stop);
        }
        finally
        {
            Core.NavigationStarting -= Start;
            Core.DOMContentLoaded -= Loaded;
            Core.NavigationCompleted -= Finish;
        }
    }

    private async Task<PageReply> ReadPageAsync(string operation, string target, int previousCount, CancellationToken stop)
    {
        var end = Environment.TickCount64 + 12_000;
        do
        {
            var page = await EvaluateAsync(operation, target, previousCount, stop);
            if (page.State != "wait") return page;
            await Task.Delay(300, stop);
        } while (Environment.TickCount64 < end);
        return new("wait");
    }

    private async Task<PageReply> EvaluateAsync(string operation, string target, int previousCount, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (!IsSiteUrl(Core.Source)) return new("wait");
        var request = JsonSerializer.Serialize(new { operation, target, previousCount }, Json);
        var value = await Core.ExecuteScriptAsync("(" + script + ")(" + request + ")").WaitAsync(stop);
        return JsonSerializer.Deserialize<PageReply>(value, Json) ?? new("wait");
    }

    public void Dispose() => form.Dispose();
}
