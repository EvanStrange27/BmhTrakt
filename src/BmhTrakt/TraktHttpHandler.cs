using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed class TraktHttpHandler(HttpMessageHandler? transport = null)
    : DelegatingHandler(transport ?? new SocketsHttpHandler { ConnectCallback = ConnectAsync })
{
    internal static readonly HttpRequestOptionsKey<AddressFamily> ConnectedFamily = new("Trakt.ConnectedFamily");
    internal static readonly HttpRequestOptionsKey<AddressFamily> RetryFamily = new("Trakt.RetryFamily");

    private static bool Interrupted(HttpRequestException error) =>
        error.HttpRequestError == HttpRequestError.SecureConnectionError &&
        error.InnerException is IOException { InnerException: SocketException
            { SocketErrorCode: SocketError.ConnectionAborted or SocketError.ConnectionReset } };

    public static string? ConnectionProblem(Exception error) => error switch
    {
        HttpRequestException e when Interrupted(e) => "Trakt 安全连接被中断，请检查网络或代理设置后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } =>
            "Trakt 安全连接失败，请检查系统时间、证书和代理设置。",
        _ => null
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
    {
        var uri = request.RequestUri;
        try { return await base.SendAsync(request, stop).ConfigureAwait(false); }
        // A TCP connection can succeed on a broken route. Only retry a reset during the
        // initial TLS handshake, before HTTP (including an OAuth POST) could be sent.
        catch (HttpRequestException error) when (Interrupted(error) && !stop.IsCancellationRequested &&
            request.RequestUri == uri && request.Options.TryGetValue(ConnectedFamily, out var family))
        {
            var other = family == AddressFamily.InterNetwork ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
            if (other == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6 ||
                other == AddressFamily.InterNetwork && !Socket.OSSupportsIPv4) throw;
            request.Options.Set(RetryFamily, other);
            try { return await base.SendAsync(request, stop).ConfigureAwait(false); }
            catch (HttpRequestException second) when (second.HttpRequestError is
                HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError) { }
            // A single-stack host may have no address in the other family.
            throw;
        }
    }

    internal static bool IsDirect(Uri? uri, DnsEndPoint endpoint) =>
        uri is { Scheme: "https", IdnHost: "api.trakt.tv" or "auth.trakt.tv" } &&
        endpoint.Host.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase) && endpoint.Port == uri.Port;

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken stop)
    {
        var request = context.InitialRequestMessage;
        var direct = IsDirect(request.RequestUri, context.DnsEndPoint);
        var socket = direct && request.Options.TryGetValue(RetryFamily, out var family)
            ? new Socket(family, SocketType.Stream, ProtocolType.Tcp)
            : new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(context.DnsEndPoint, stop).ConfigureAwait(false);
            if (direct && socket.RemoteEndPoint is IPEndPoint peer)
                request.Options.Set(ConnectedFamily, peer.Address.IsIPv4MappedToIPv6
                    ? AddressFamily.InterNetwork : peer.AddressFamily);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
}
