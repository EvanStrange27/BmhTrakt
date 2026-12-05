using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BmhTrakt;

internal static class ImdbEdgeLogin
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(1), MaxResponseContentBufferSize = 16 * 1024
    };

    internal sealed record Endpoint(Uri HttpAddress, Uri BrowserSocket);

    public static async Task<bool> ImportAsync(string profile, Func<bool> confirm,
        Func<Uri, CancellationToken, Task> import, CancellationToken stop)
    {
        var edge = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe", "", null) as string;
        if (edge is null || !File.Exists(edge)) throw new InvalidOperationException("请安装 Microsoft Edge 以登录 IMDb。");
        Directory.CreateDirectory(profile);
        var endpointFile = Path.Combine(profile, "DevToolsActivePort");
        var existing = await ReadEndpointAsync(endpointFile, stop);
        var start = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var arg in new[] { "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                     "--user-data-dir=" + profile, "--no-first-run", "https://www.imdb.com/registration/signin/" })
            start.ArgumentList.Add(arg);
        using var launcher = Process.Start(start) ?? throw new InvalidOperationException("无法打开 IMDb 登录窗口。");
        Endpoint? opened = null;
        bool close = false;
        try
        {
            // Edge can hand off to another process. Its profile file and the live browser socket form the readiness check.
            opened = existing ?? await WaitForEndpointAsync(endpointFile, stop);
            if (!confirm())
            {
                close = true;
                return false;
            }
            var current = await ReadEndpointAsync(endpointFile, stop);
            if (current != opened)
                throw new InvalidOperationException("IMDb 登录窗口的连接已变化，请将专用窗口保持打开后重试。");
            await import(opened.HttpAddress, stop);
            close = true;
            return true;
        }
        finally
        {
            if ((close || stop.IsCancellationRequested) && existing is null && opened is not null)
                await CloseBrowserAsync(opened);
        }
    }

    private static async Task<Endpoint> WaitForEndpointAsync(string file, CancellationToken stop)
    {
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop);
        startup.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            while (true)
            {
                if (await ReadEndpointAsync(file, startup.Token) is { } endpoint) return endpoint;
                await Task.Delay(200, startup.Token);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new InvalidOperationException("无法连接 IMDb 专用登录窗口。请关闭该 Edge 窗口，再点「登录 IMDb」。");
        }
    }

    internal static async Task<Endpoint?> ReadEndpointAsync(string file, CancellationToken stop)
    {
        try
        {
            var lines = await File.ReadAllLinesAsync(file, stop);
            const string prefix = "/devtools/browser/";
            if (lines.Length < 2 || !int.TryParse(lines[0], out var port) || port is < 1 or > 65535 ||
                !lines[1].StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(lines[1][prefix.Length..], "D", out _))
                return null;
            var endpoint = new Endpoint(new($"http://127.0.0.1:{port}/"), new($"ws://127.0.0.1:{port}{lines[1]}"));
            using var response = await Http.GetAsync(new Uri(endpoint.HttpAddress, "json/version"), stop);
            if (!response.IsSuccessStatusCode) return null;
            using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(stop));
            var root = data.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("Browser", out var browser) &&
                browser.ValueKind == JsonValueKind.String && browser.GetString()!.StartsWith("Edg/", StringComparison.Ordinal) &&
                root.TryGetProperty("webSocketDebuggerUrl", out var socket) && socket.ValueKind == JsonValueKind.String &&
                socket.GetString() == endpoint.BrowserSocket.AbsoluteUri ? endpoint : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpRequestException or JsonException) { return null; }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return null; }
    }

    private static async Task CloseBrowserAsync(Endpoint endpoint)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        try
        {
            await socket.ConnectAsync(endpoint.BrowserSocket, timeout.Token);
            await socket.SendAsync("{\"id\":1,\"method\":\"Browser.close\"}"u8.ToArray(), WebSocketMessageType.Text, true, timeout.Token);
        }
        catch (Exception error) when (error is WebSocketException or OperationCanceledException) { }
    }
}
