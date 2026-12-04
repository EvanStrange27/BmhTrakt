using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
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

    private static ProcessStartInfo CreateStartInfo(RatingSite site, string command, params string[] args)
    {
        if (site == RatingSite.Imdb)
        {
            var script = command == "mcp" ? "imdb-personal-mcp.exe" : "imdb-auth.exe";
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
        var douban = Command(Path.Combine(node.Trim('"'), "node.exe"), [entry, command, .. args]);
        douban.Environment["DOUBAN_CLI_HOME"] = DoubanSession;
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

    private static Process Start(ProcessStartInfo start)
    {
        var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 MCP 进程。");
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
                TimeSpan.FromMinutes(4), "豆瓣登录未完成，请在浏览器完成登录或访问验证后重试。", stop);
            return true;
        }

        var import = CreateStartInfo(site, "auth");
        var edge = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe", "", null) as string;
        if (edge is null || !File.Exists(edge)) throw new InvalidOperationException("请安装 Microsoft Edge 以登录 IMDb。");
        var profile = Path.Combine(Root, "ImdbEdge");
        Directory.CreateDirectory(profile);
        var endpointFile = Path.Combine(profile, "DevToolsActivePort");
        File.Delete(endpointFile);
        var start = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (var arg in new[] { "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=0",
                     "--user-data-dir=" + profile, "--no-first-run", "https://www.imdb.com/registration/signin/" })
            start.ArgumentList.Add(arg);
        var browser = Process.Start(start) ?? throw new InvalidOperationException("无法打开 IMDb 登录窗口。");
        try
        {
            if (!importImdb()) return false;
            stop.ThrowIfCancellationRequested();
            if (browser.HasExited || !File.Exists(endpointFile) ||
                !int.TryParse((await File.ReadAllLinesAsync(endpointFile, stop)).FirstOrDefault(), out var port) ||
                port is < 1 or > 65535)
                throw new InvalidOperationException("IMDb 登录窗口已关闭或无法连接，请重新登录。");
            import.ArgumentList.Add("--cdp-url");
            import.ArgumentList.Add($"http://127.0.0.1:{port}");
            await RunAsync(import, TimeSpan.FromSeconds(20), "IMDb 会话导入失败。请在登录窗口进入 IMDb 首页后重试。", stop);
            return true;
        }
        finally { Close(browser); }
    }

    private static async Task RunAsync(ProcessStartInfo start, TimeSpan limit, string failure, CancellationToken stop)
    {
        var process = Start(start);
        try
        {
            var drained = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, stop);
            await process.WaitForExitAsync(stop).WaitAsync(limit, stop);
            await drained;
            if (process.ExitCode != 0) throw new InvalidOperationException(failure);
        }
        finally { Close(process); }
    }
}
