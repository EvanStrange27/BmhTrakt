using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using BmhTrakt;

internal static class TraktHttpChecks
{
    private sealed class Transport(Func<HttpRequestMessage, int, HttpResponseMessage> send) : HttpMessageHandler
    {
        public int Attempts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop) =>
            Task.FromResult(send(request, ++Attempts));
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        var auth = new Uri("https://auth.trakt.tv/oauth/token");
        var api = new Uri("https://api.trakt.tv/users/settings");
        check(TraktHttpHandler.IsDirect(auth, new(auth.Host, 443)) &&
            TraktHttpHandler.IsDirect(api, new(api.Host, 443)) &&
            !TraktHttpHandler.IsDirect(api, new("127.0.0.1", 7897)) &&
            !TraktHttpHandler.IsDirect(api, new(api.Host, 8080)) &&
            !TraktHttpHandler.IsDirect(new("https://example.org/"), new("example.org", 443)),
            "only direct connections to Trakt API and OAuth hosts permit an address-family retry");

        static HttpRequestException Reset(SocketError code = SocketError.ConnectionAborted) =>
            new(HttpRequestError.SecureConnectionError, "SSL failed", new IOException("read", new SocketException((int)code)));
        var certificate = new HttpRequestException(HttpRequestError.SecureConnectionError, "hidden-detail",
            new AuthenticationException("hidden-certificate"));
        check(TraktHttpHandler.ConnectionProblem(Reset())?.Contains("中断") == true &&
            WatchEngine.ErrorText(certificate).Contains("证书") && !WatchEngine.ErrorText(certificate).Contains("hidden"),
            "TLS diagnostics distinguish transport aborts from certificate problems without exposing exception details");

        if (Socket.OSSupportsIPv4 && Socket.OSSupportsIPv6)
        {
            foreach (var first in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
            {
                var ipv4 = first == AddressFamily.InterNetwork;
                var expected = ipv4 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
                var transport = new Transport((request, attempt) =>
                {
                    if (attempt == 1)
                    {
                        request.Options.Set(TraktHttpHandler.ConnectedFamily, first);
                        throw Reset(ipv4 ? SocketError.ConnectionAborted : SocketError.ConnectionReset);
                    }
                    check(request.Options.TryGetValue(TraktHttpHandler.RetryFamily, out var retry) && retry == expected &&
                        request.RequestUri == auth && request.Method == HttpMethod.Post &&
                        request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() == "mock",
                        "OAuth POST keeps its URL and body when the first TLS handshake is interrupted");
                    return new(HttpStatusCode.OK);
                });
                using var client = new HttpClient(new TraktHttpHandler(transport));
                using var response = await client.PostAsync(auth, new StringContent("mock"));
                check(response.IsSuccessStatusCode && transport.Attempts == 2, "retry once on the other IP family");
            }
            await FailureAsync(Reset(), 2);
        }
        await FailureAsync(certificate, 1);
        await FailureAsync(Reset(), 1, proxy: true);
        await FailureAsync(Reset(), 1, redirect: true);
        await FailureAsync(Reset(), 1, cancel: true);
        await FailureAsync(new HttpRequestException(HttpRequestError.ConnectionError, "after send", Reset().InnerException), 1);
        var denied = new Transport((_, _) => new(HttpStatusCode.Unauthorized));
        using var http = new HttpClient(new TraktHttpHandler(denied));
        using var result = await http.GetAsync(api);
        check(result.StatusCode == HttpStatusCode.Unauthorized && denied.Attempts == 1, "HTTP errors stay with the auth flow");

        async Task FailureAsync(HttpRequestException failure, int attempts, bool proxy = false, bool redirect = false, bool cancel = false)
        {
            using var stop = new CancellationTokenSource();
            var transport = new Transport((request, _) =>
            {
                if (!proxy) request.Options.Set(TraktHttpHandler.ConnectedFamily, AddressFamily.InterNetwork);
                if (redirect) request.RequestUri = auth;
                if (cancel) stop.Cancel();
                throw failure;
            });
            using var client = new HttpClient(new TraktHttpHandler(transport));
            try { using var unexpected = await client.GetAsync(api, stop.Token); throw new InvalidOperationException(); }
            catch (HttpRequestException e) when (e == failure) { }
            catch (OperationCanceledException) when (cancel) { }
            check(transport.Attempts == attempts, $"bounded Trakt TLS retry for {failure.HttpRequestError}, proxy={proxy}, redirect={redirect}, cancel={cancel}");
        }
    }
}
