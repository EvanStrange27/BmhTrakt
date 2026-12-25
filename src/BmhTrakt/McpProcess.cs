using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BmhTrakt;

internal sealed class McpProcess : IAsyncDisposable
{
    private static readonly string Root = Path.Combine(LocalStore.AppData, "Mcp");
    private static readonly string ImdbDirectory = Path.Combine(Root, "Imdb");
    private static readonly string ImdbSession = Path.Combine(Root, "ImdbSession");
    private static readonly string DoubanDirectory = Path.Combine(Root, "Douban");
    private static readonly string DoubanSession = Path.Combine(Root, "DoubanSession");
    private readonly Process process;

    public McpClient Client { get; }

    private McpProcess(Process process, McpClient client)
    {
        this.process = process;
        Client = client;
    }

    public static Task<McpProcess> OpenAsync(RatingSite site, CancellationToken stop) =>
        OpenAsync(CreateStartInfo(site, "mcp"), stop);

    internal static async Task<McpProcess> OpenAsync(ProcessStartInfo start, CancellationToken stop)
    {
        var process = Start(start);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var transport = new StreamClientTransport(process.StandardInput.BaseStream, process.StandardOutput.BaseStream);
            var options = new McpClientOptions { ProtocolVersion = "2025-11-25" };
            var client = await McpClient.CreateAsync(transport, options, cancellationToken: timeout.Token).ConfigureAwait(false);
            return new(process, client);
        }
        catch (Exception error)
        {
            Close(process);
            stop.ThrowIfCancellationRequested();
            if (error is OperationCanceledException) throw new TimeoutException("连接 MCP 超时。");
            throw new InvalidOperationException("无法连接本地 MCP，请检查安装。", error);
        }
    }

    internal static ProcessStartInfo WatchStartInfo(RatingSite site) => CreateStartInfo(site, "watch");

    private static ProcessStartInfo CreateStartInfo(RatingSite site, string command, params string[] args)
    {
        if (site == RatingSite.Imdb)
        {
            var script = command switch { "watch" => "python.exe", "mcp" => "imdb-personal-mcp.exe", _ => "imdb-auth.exe" };
            if (command == "watch") args = ["-I", "-u", Path.Combine(AppContext.BaseDirectory, "Watch", "Imdb.py")];
            var executable = Path.Combine(ImdbDirectory, "Scripts", script);
            if (!File.Exists(executable)) throw new InvalidOperationException("请先安装 IMDb MCP（见 README）。");
            var start = Command(executable, args);
            start.Environment["IMDB_DATA_DIR"] = ImdbSession;
            start.Environment["IMDB_COOKIE_FILE"] = Path.Combine(ImdbSession, "cookie.txt");
            start.Environment["IMDB_CDP_URL"] = "";
            start.Environment["PYTHONUTF8"] = "1";
            return start;
        }

        var entry = Path.Combine(DoubanDirectory, "node_modules", "douban-cli", "dist", "index.js");
        if (!File.Exists(entry)) throw new InvalidOperationException("请先安装豆瓣 MCP（见 README）。");
        var node = Array.Find(
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator),
            path => Path.IsPathFullyQualified(path.Trim('"')) && File.Exists(Path.Combine(path.Trim('"'), "node.exe")));
        if (node is null) throw new InvalidOperationException("请安装 Node.js 22.13 或更新版本并重新打开应用。");
        var douban = Command(Path.Combine(node.Trim('"'), "node.exe"), command == "watch" ?
            [Path.Combine(AppContext.BaseDirectory, "Watch", "Douban.mjs"), Path.GetDirectoryName(entry)!] :
            [entry, command, .. args]);
        douban.Environment["DOUBAN_CLI_HOME"] = DoubanSession;
        douban.StandardErrorEncoding = Encoding.UTF8;
        // The MCP server spawns another Node process for each call. Pass the same
        // network handling to those children, the login window and the watch adapter.
        var network = new Uri(Path.Combine(AppContext.BaseDirectory, "Watch", "DoubanNetwork.mjs"));
        douban.Environment["NODE_OPTIONS"] = "--import=" + network.AbsoluteUri;
        return douban;
    }

    private static ProcessStartInfo Command(string path, params string[] args)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var (name, value) in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            start.Environment[name] = value;
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static Process Start(ProcessStartInfo start, DataReceivedEventHandler? onError = null)
    {
        var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 MCP 进程。");
        if (onError is not null) process.ErrorDataReceived += onError;
        process.BeginErrorReadLine();
        return process;
    }

    private static void Close(Process process)
    {
        using (process)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close(process);
        await Client.DisposeAsync().ConfigureAwait(false);
    }

    public static string? ImdbViewer()
    {
        try
        {
            using var cookie = File.OpenRead(Path.Combine(ImdbSession, "cookie.txt"));
            return "mcp:" + Convert.ToHexString(SHA256.HashData(cookie));
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static async Task<bool> SignInAsync(RatingSite site, Func<bool> importImdb, CancellationToken stop)
    {
        if (site == RatingSite.Douban)
        {
            await RunAsync(CreateStartInfo(site, "login", "--launch", "--browser", "edge", "--json"),
                TimeSpan.FromMinutes(4), "豆瓣登录未完成，请在浏览器完成登录或访问验证后重试。", stop, DoubanLoginError);
            return true;
        }

        var auth = CreateStartInfo(site, "auth");
        return await ImdbEdgeLogin.ImportAsync(Path.Combine(Root, "ImdbEdge"), importImdb, (endpoint, token) =>
        {
            auth.ArgumentList.Add("--cdp-url");
            auth.ArgumentList.Add(endpoint.GetLeftPart(UriPartial.Authority));
            return RunAsync(auth, TimeSpan.FromSeconds(20),
                "IMDb 会话导入失败。请在登录窗口进入 IMDb 首页后重试。", token);
        }, stop);
    }

    internal static string? DoubanLoginError(string? line)
    {
        // The CLI interleaves interactive prompts and JSON on stderr. Do not
        // display or store the original message, which can contain account data.
        if (line is not { Length: > 0 and <= 16384 } || line[0] != '{') return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var error = document.RootElement.Prop("error");
            if (error.Text("command") != "login") return null;
            return error.Text("code") switch
            {
                "NETWORK_ERROR" => "豆瓣账号验证时连接中断，请检查网络或代理后再试。",
                "HTTP_ERROR" when error.Text("message")?.Contains("challenge", StringComparison.OrdinalIgnoreCase) == true =>
                    "豆瓣要求访问验证，请在浏览器中完成验证后再试。",
                "HTTP_ERROR" => "豆瓣暂时无法确认登录状态，请稍后再试。",
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    private static async Task RunAsync(ProcessStartInfo start, TimeSpan limit, string failure, CancellationToken stop,
        Func<string?, string?>? describeError = null)
    {
        string? problem = null;
        var process = Start(start, describeError is null ? null : (_, e) => problem ??= describeError(e.Data));
        try
        {
            var drained = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, stop);
            await process.WaitForExitAsync(stop).WaitAsync(limit, stop);
            await drained;
            if (process.ExitCode != 0) throw new InvalidOperationException(problem ?? failure);
        }
        finally { Close(process); }
    }
}
