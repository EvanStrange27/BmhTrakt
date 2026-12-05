using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BmhTrakt;

internal static class ImdbEdgeLoginChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("BmhTrakt-edge-");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var portFile = Path.Combine(directory.FullName, "DevToolsActivePort");
        var nonce = $"/devtools/browser/{Guid.NewGuid():D}";
        var advertised = new[] { port.ToString(), nonce };
        try
        {
            check(await ImdbEdgeLogin.ReadEndpointAsync(portFile, limit.Token) is null,
                "a missing Edge endpoint is treated as still starting");
            await File.WriteAllLinesAsync(portFile, ["bad port", nonce], limit.Token);
            check(await ImdbEdgeLogin.ReadEndpointAsync(portFile, limit.Token) is null,
                "a malformed Edge endpoint is ignored");

            await File.WriteAllLinesAsync(portFile, advertised, limit.Token);
            var first = ReplyAsync(nonce);
            var endpoint = await ImdbEdgeLogin.ReadEndpointAsync(portFile, limit.Token);
            await first;
            var second = ReplyAsync(nonce);
            var reconnected = await ImdbEdgeLogin.ReadEndpointAsync(portFile, limit.Token);
            await second;
            check(endpoint is not null && endpoint.HttpAddress.IsLoopback && endpoint == reconnected &&
                File.ReadAllLines(portFile).SequenceEqual(advertised),
                "a running Edge profile can be reattached and keeps its port file");

            var stale = ReplyAsync($"/devtools/browser/{Guid.NewGuid():D}");
            check(await ImdbEdgeLogin.ReadEndpointAsync(portFile, limit.Token) is null,
                "another browser using the stale port cannot supply the session");
            await stale;
        }
        finally
        {
            File.Delete(portFile);
            directory.Delete();
        }

        async Task ReplyAsync(string path)
        {
            using var connection = await listener.AcceptTcpClientAsync(limit.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync(limit.Token) is { Length: > 0 }) { }
            var body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Browser = "Edg/158.0", webSocketDebuggerUrl = $"ws://127.0.0.1:{port}{path}"
            });
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, limit.Token);
            await stream.WriteAsync(body, limit.Token);
        }
    }
}
