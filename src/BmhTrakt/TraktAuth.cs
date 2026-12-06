using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace BmhTrakt;

internal sealed record TraktToken(string Access, string Refresh, DateTimeOffset Expires);

internal sealed partial class TraktClient(LocalStore store, HttpClient http)
{
    public const string RedirectUri = "http://127.0.0.1:17381/";
    internal const string UserAgent = "BmhTrakt/1.0";
    private static readonly Uri Api = new("https://api.trakt.tv/");
    private static readonly Uri Auth = new("https://auth.trakt.tv/");

    public string? ClientId => store.Get("client_id");
    private TraktToken? Token => store.GetSecret("oauth") is string json
        ? JsonSerializer.Deserialize<TraktToken>(json) : null;
    public bool IsAuthorized => Token is not null;

    public void SetClientId(string clientId)
    {
        if (ClientId is { } old && old != clientId && IsAuthorized)
            throw new InvalidOperationException("请先断开现有的 Trakt 授权，再更换 Client ID。");
        store.Set("client_id", clientId);
    }

    public void Disconnect() => store.Set("oauth", null);

    public async Task<string> AuthorizeAsync(CancellationToken stop)
    {
        var id = ClientId ?? throw new InvalidOperationException("请先填写 Trakt Client ID。");
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var listener = new TcpListener(IPAddress.Loopback, 17381);
        listener.Start();
        try
        {
            var url = new Uri(Auth, $"oauth/authorize?response_type=code&client_id={Escape(id)}" +
                $"&redirect_uri={Escape(RedirectUri)}&state={Escape(state)}&code_challenge={Escape(challenge)}&code_challenge_method=S256");
            OpenBrowser(url.ToString());
            var code = await WaitForCodeAsync(listener, state, token);
            var auth = await FetchTokenAsync(new
            {
                grant_type = "authorization_code", code, client_id = id,
                redirect_uri = RedirectUri, code_verifier = verifier
            }, token);
            var account = AccountName(await RequestAsync("users/settings", HttpMethod.Get, null, auth.Access, token));
            store.SetAccount(account, JsonSerializer.Serialize(auth));
            return account;
        }
        finally { listener.Stop(); }
    }

    private static async Task<string> WaitForCodeAsync(TcpListener listener, string expectedState, CancellationToken stop)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(stop);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await using var stream = connection.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var line = await reader.ReadLineAsync(timeout.Token);
                var request = line?.Split(' ', 3);
                if (request is not ["GET", var target, _] || !target.StartsWith("/?", StringComparison.Ordinal)) continue;
                var query = HttpUtility.ParseQueryString(target[1..]);
                if (query["state"] != expectedState) continue;
                var code = query["code"];
                var message = code is not null ? "Authorization received. Return to the Windows app." : "Authorization declined.";
                var body = Encoding.UTF8.GetBytes(message);
                var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n" +
                    $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(header, timeout.Token);
                await stream.WriteAsync(body, timeout.Token);
                return code ?? throw new InvalidOperationException("Trakt 授权未完成。");
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (IOException) when (!stop.IsCancellationRequested) { }
        }
    }

    private async Task<TraktToken> FetchTokenAsync(object payload, CancellationToken stop)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Auth, "oauth/token"))
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.UserAgent.ParseAdd(UserAgent);
        using var response = await http.SendAsync(request, stop);
        response.EnsureSuccessStatusCode();
        var json = await ReadJsonAsync(response, stop);
        return new(json.Text("access_token") ?? throw new InvalidDataException("Trakt 未返回访问令牌。"),
            json.Text("refresh_token") ?? throw new InvalidDataException("Trakt 未返回刷新令牌。"),
            DateTimeOffset.UtcNow.AddSeconds(json.Number("expires_in") ?? 3600));
    }

    private void SaveToken(TraktToken token) => store.SetSecret("oauth", JsonSerializer.Serialize(token));

    private async Task<TraktToken> RefreshAsync(TraktToken token, CancellationToken stop)
    {
        TraktToken refreshed;
        try
        {
            refreshed = await FetchTokenAsync(new
            {
                grant_type = "refresh_token", refresh_token = token.Refresh, client_id = ClientId, redirect_uri = RedirectUri
            }, stop);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new HttpRequestException("Trakt 无法刷新此授权。请在账号面板重新授权。", error, HttpStatusCode.Unauthorized);
        }
        SaveToken(refreshed);
        return refreshed;
    }

    private async Task<JsonElement> AuthedAsync(string path, HttpMethod method, object? payload, CancellationToken stop,
        Action<HttpResponseMessage>? headers = null)
    {
        var token = Token ?? throw new InvalidOperationException("请先连接 Trakt。");
        if (token.Expires < DateTimeOffset.UtcNow.AddMinutes(1)) token = await RefreshAsync(token, stop);
        try { return await RequestAsync(path, method, payload, token.Access, stop, headers); }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
        {
            token = await RefreshAsync(token, stop);
            return await RequestAsync(path, method, payload, token.Access, stop, headers);
        }
    }

    public async Task<string> CheckAccountAsync(CancellationToken stop)
    {
        var account = AccountName(await AuthedAsync("users/settings", HttpMethod.Get, null, stop));
        if (store.CurrentAccount != account)
            throw new InvalidOperationException("当前授权与已绑定的 Trakt 帐号不同，请重新授权。");
        return account;
    }

    private static string AccountName(JsonElement json) => json.Prop("user").Prop("ids").Text("slug")
        ?? json.Prop("user").Text("username") ?? throw new InvalidDataException("Trakt 未返回已登录的用户。");

    private async Task<JsonElement> RequestAsync(string path, HttpMethod method, object? payload, string? token,
        CancellationToken stop, Action<HttpResponseMessage>? headers = null)
    {
        var id = ClientId ?? throw new InvalidOperationException("请先填写 Trakt Client ID。");
        using var request = new HttpRequestMessage(method, new Uri(Api, path));
        request.Headers.Add("trakt-api-version", "2");
        request.Headers.Add("trakt-api-key", id);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        using var response = await http.SendAsync(request, stop);
        response.EnsureSuccessStatusCode();
        headers?.Invoke(response);
        return await ReadJsonAsync(response, stop);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken stop)
    {
        if (response.StatusCode == HttpStatusCode.NoContent) return default;
        await using var stream = await response.Content.ReadAsStreamAsync(stop);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: stop);
        return document.RootElement.Clone();
    }

    public static void OpenBrowser(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
