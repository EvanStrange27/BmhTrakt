using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace BmhTrakt;

// Observe only the official page's response to this vote. The page owns the request and its credentials.
internal sealed class ImdbReceipt : IDisposable
{
    private readonly CoreWebView2 core;
    private readonly string id;
    private readonly int stars;
    private bool closed;
    private readonly TaskCompletionSource<PageReply> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<PageReply> Result => result.Task;

    public ImdbReceipt(CoreWebView2 core, string target, int stars)
    {
        this.core = core;
        id = new Uri(target).Segments[^1].Trim('/');
        this.stars = stars;
        core.WebResourceResponseReceived += OnResponse;
    }

    private async void OnResponse(object? sender, CoreWebView2WebResourceResponseReceivedEventArgs args)
    {
        try
        {
            var request = args.Request;
            if (request.Method != "POST" || !Uri.TryCreate(request.Uri, UriKind.Absolute, out var url) ||
                url.Scheme != "https" || !url.IsDefaultPort || !(url.Host == "graphql.imdb.com" ||
                url.Host.EndsWith(".graphql.imdb.com", StringComparison.OrdinalIgnoreCase) ||
                (url.Host == "www.imdb.com" && url.AbsolutePath.Contains("/graphql", StringComparison.OrdinalIgnoreCase)))) return;
            var response = args.Response;
            if (response.Headers.Contains("Content-Length") &&
                long.TryParse(response.Headers.GetHeader("Content-Length"), out var size) && size > 64 * 1024) return;
            using var content = await response.GetContentAsync();
            if (closed || content is null) return;
            var body = await SmallJsonAsync(content);
            if (closed || body.ValueKind != JsonValueKind.Object) return;
            int status = response.StatusCode;
            if (Interpret(default, body, id, stars, status) is { } explicitReceipt)
            {
                result.TrySetResult(explicitReceipt);
                return;
            }
            if (body.Prop("data").Prop("rateTitle").ValueKind == JsonValueKind.Undefined && !body.Prop("errors").Items().Any()) return;
            var payload = default(JsonElement);
            if (request.Content is { CanSeek: true } sent)
            {
                var position = sent.Position;
                try { sent.Position = 0; payload = await SmallJsonAsync(sent); }
                finally { sent.Position = position; }
            }
            if (!closed && Interpret(payload, body, id, stars, status) is { } receipt)
                result.TrySetResult(receipt);
        }
        // Some WebView versions or site responses expose no body. The same-page notice and read-only check remain available.
        catch (Exception) { }
    }

    private static async Task<JsonElement> SmallJsonAsync(Stream stream)
    {
        const int limit = 64 * 1024;
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await stream.ReadAsync(buffer)) > 0)
        {
            if (data.Length + count > limit) return default;
            data.Write(buffer, 0, count);
        }
        if (data.Length == 0) return default;
        using var doc = JsonDocument.Parse(data.ToArray());
        return doc.RootElement.Clone();
    }

    internal static PageReply? Interpret(JsonElement request, JsonElement response, string id, int stars, int httpStatus)
    {
        var vars = request.Prop("variables");
        var input = vars.Prop("input");
        if (input.ValueKind != JsonValueKind.Object) input = vars;
        bool matches = (input.Text("titleId") ?? input.Text("id")) == id && (input.Number("rating") ?? input.Number("value")) == stars;
        bool thisVote = matches &&
            (request.Text("operationName")?.Contains("ratetitle", StringComparison.OrdinalIgnoreCase) == true ||
             request.Text("query")?.Contains("rateTitle", StringComparison.Ordinal) == true);
        var errors = response.Prop("errors").Items().ToArray();
        if (errors.Length > 0)
        {
            if (!thisVote || httpStatus >= 500 || httpStatus == 429) return null;
            if (httpStatus == 401 || errors.Any(e => e.Prop("extensions").Text("code") is "UNAUTHENTICATED" or "UNAUTHORIZED" or "AUTHENTICATION_REQUIRED"))
                return new("login");
            if (errors.Any(e => e.Prop("extensions").Text("code") is "CAPTCHA_REQUIRED" or "CHALLENGE_REQUIRED")) return new("challenge");
            return new("rejected");
        }
        if (httpStatus < 200 || httpStatus >= 300) return null;
        var vote = response.Prop("data").Prop("rateTitle");
        if (vote.ValueKind != JsonValueKind.Object) return null;
        var title = vote.Prop("title");
        var titleId = title.Text("id") ?? vote.Text("titleId");
        var value = title.Prop("userRating").Number("value") ?? vote.Prop("rating").Number("value") ?? vote.Number("rating");
        if ((titleId is not null && titleId != id) || (value is not null && value != stars)) return null;
        if (value == stars && (titleId == id || matches)) return new("saved");
        return matches && vote.Prop("success").ValueKind == JsonValueKind.True ? new("saved") : null;
    }

    public void Dispose()
    {
        closed = true;
        core.WebResourceResponseReceived -= OnResponse;
    }
}
