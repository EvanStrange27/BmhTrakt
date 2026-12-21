using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace BmhTrakt.Agent;

internal static class AgentClient
{
    private static readonly string Installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BmhTrakt.Desktop", "BmhTrakt.exe");

    public static async Task<Reply> ExecuteAsync(Request request, CancellationToken stop)
    {
        if (request.Validate() is string problem) return Reply.Error("invalid_arguments", problem);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        try
        {
            var token = timeout.Token;
            var call = request.Command == "start" ? new Request("status", new()) : request;
            var reply = await SendAsync(call, token);
            if (reply is null)
            {
                if (FindRunningApp() is int id)
                    return new(false, "unavailable", "检测到托盘进程，但接口暂不可用。请重试或从托盘更新至 1.4.0 及以上版本。",
                        JsonSerializer.SerializeToElement(new { running = true, pid = id, installed = true }));
                if (request.Command == "status")
                    return Reply.Success(new { running = false, installed = File.Exists(Installed) }, "not_running", "当前会话未检测到托盘接口。");
                if (request.Command != "start") return Reply.Error("not_running", "未连接托盘应用，请先执行 start。");
                if (!File.Exists(Installed)) return Reply.Error("not_installed", "请先安装 BmhTrakt 1.4.0 或更新版本。");
                using var process = Process.Start(new ProcessStartInfo(Installed) { UseShellExecute = false, CreateNoWindow = true });
                return await WaitForAppAsync(null, null, token);
            }
            if (reply.Code == "restarting")
                return await WaitForAppAsync(reply.Data!.Value.GetProperty("pid").GetInt32(), request.Text("version"), token);
            if (reply.Code == "quitting")
            {
                var pid = reply.Data!.Value.GetProperty("pid").GetInt32();
                try
                {
                    using var process = Process.GetProcessById(pid);
                    await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(30), token);
                }
                catch (ArgumentException) { }
                return Reply.Success(new { running = false, pid }, "stopped");
            }
            return reply;
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException)
        { return Reply.Error("timeout", "等待超时。操作可能仍在执行，请先查询 status，避免重复发起。"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        { return Reply.Error("unavailable", "无法连接应用或连接已断开，请检查当前 Windows 用户下的安装和运行状态。"); }
    }

    private static int? FindRunningApp()
    {
        using var self = Process.GetCurrentProcess();
        var current = Path.Combine(Path.GetDirectoryName(Installed)!, "current", "BmhTrakt.exe");
        var processes = Process.GetProcessesByName("BmhTrakt");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (process.SessionId == self.SessionId &&
                        string.Equals(process.MainModule?.FileName, current, StringComparison.OrdinalIgnoreCase)) return process.Id;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return null;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    private static async Task<Reply?> SendAsync(Request request, CancellationToken stop)
    {
        using var pipe = new NamedPipeClientStream(".", Wire.Name, PipeDirection.InOut, Wire.Options, TokenImpersonationLevel.Identification);
        try { await pipe.ConnectAsync(1200, stop); }
        catch (TimeoutException) { return null; }
        await Wire.WriteAsync(pipe, request, Wire.RequestLimit, stop);
        var reply = await Wire.ReadAsync<Reply>(pipe, Wire.ResponseLimit, stop);
        if (reply.Code is "restarting" or "quitting")
            await pipe.WriteAsync(new byte[] { 1 }, stop);
        return reply;
    }

    private static async Task<Reply> WaitForAppAsync(int? oldPid, string? target, CancellationToken stop)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(oldPid.HasValue ? 90 : 25))
        {
            await Task.Delay(400, stop);
            Reply? reply;
            try { reply = await SendAsync(new("status", new()), stop); }
            catch (IOException) { continue; }
            if (reply?.Ok != true || reply.Data is not { } data || data.GetProperty("pid").GetInt32() == oldPid) continue;
            if (target is not null && data.GetProperty("version").GetString() != target)
                return new(false, "version_mismatch", "应用已重新启动，但版本与目标不一致。", data);
            return reply with { Code = target is null ? "started" : "updated" };
        }
        return Reply.Error("start_timeout", "尚未检测到新进程，请用 status 核对。");
    }
}
