using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using BmhTrakt.Agent;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using MessageBox = System.Windows.MessageBox;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    internal static string UpdateRepository => typeof(TrayApp).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "UpdateRepository").Value!;

    private static UpdateManager NewUpdateManager() => new(new GithubSource(UpdateRepository, null, false));
    private static bool Installed => VelopackLocator.IsCurrentSet && VelopackLocator.Current.CurrentlyInstalledVersion is not null;

    internal static Reply? CheckTarget(Request request, string version, string? sha256)
    {
        if (request.Text("version") != version)
            return Reply.Error("version_mismatch", $"当前稳定版为 {version}，请重新核对目标版本。");
        if (sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit) ||
            request.Text("sha256") is string expected && !string.Equals(expected, sha256, StringComparison.OrdinalIgnoreCase))
            return Reply.Error("checksum_mismatch", "更新清单缺少有效的 SHA-256 或与指定值不符。");
        return null;
    }

    internal static async Task<bool> VerifyPackageAsync(string path, long size, string sha256, CancellationToken stop)
    {
        await using var file = File.OpenRead(path);
        return file.Length == size && string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(file, stop)),
            sha256, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Reply> AgentUpdateAsync(Request request)
    {
        updating = true;
        try
        {
            if (!Installed) return Reply.Error("not_installed", "仅已安装的 BmhTrakt 支持更新。");
            var manager = NewUpdateManager();
            return await RunUpdateAsync(request, manager, VelopackLocator.Current.PackagesDir,
                () => CannotExit || stopping, percent => downloadPercent = percent, target =>
                {
                    manager.WaitExitThenApplyUpdates(target, silent: true, restart: true);
                    agentExiting = true;
                }, exit.Token);
        }
        catch (Exception) when (!exit.IsCancellationRequested)
        { return Reply.Error("update_failed", "更新未完成，请检查 GitHub 连接、更新包和磁盘空间。"); }
        finally { updating = false; downloadPercent = null; }
    }

    internal static async Task<Reply> RunUpdateAsync(Request request, UpdateManager manager, string? packages,
        Func<bool> busy, Action<int> progress, Action<VelopackAsset> restart, CancellationToken stop)
    {
        var available = await manager.CheckForUpdatesAsync().WaitAsync(stop);
        var current = manager.CurrentVersion!.ToString();
        var pending = manager.UpdatePendingRestart?.Version.ToString();
        if (available is null)
        {
            if (request.Command != "update_check" && request.Text("version") != current)
                return Reply.Error("no_update", "未发现指定的稳定版更新。");
            return Reply.Success(new { current, available = false, pending }, "up_to_date");
        }
        var target = available.TargetFullRelease;
        var version = target.Version.ToString();
        var sha256 = target.SHA256;
        if (request.Command == "update_check")
            return Reply.Success(new { current, available = true, version, sha256, target.Size, pending }, "available");
        if (CheckTarget(request, version, sha256) is { } problem) return problem;
        if (target.FileName != $"BmhTrakt.Desktop-{version}-full.nupkg" || packages is null)
            return Reply.Error("invalid_feed", "更新清单没有指定对应版本的完整安装包。");
        if (pending != version)
        {
            if (request.Command == "update_apply")
                return Reply.Error("not_downloaded", "请先下载指定版本。");
            progress(0);
            await manager.DownloadUpdatesAsync(available, progress, stop);
        }
        if (manager.UpdatePendingRestart?.Version.ToString() != version ||
            !await VerifyPackageAsync(Path.Combine(packages, target.FileName), target.Size, sha256!, stop))
            return Reply.Error("checksum_mismatch", "下载的更新包未通过校验，已停止更新。");
        var details = new { current, version, sha256, verified = true, pid = Environment.ProcessId };
        if (request.Command == "update_download") return Reply.Success(details, "downloaded");
        if (busy())
            return new(false, "busy", "下载已完成，请等同步结束并关闭应用窗口后再执行 update apply。",
                Reply.Success(details).Data);
        restart(target);
        return Reply.Success(details, "restarting");
    }

    private async Task CheckUpdatesAsync(ToolStripMenuItem menu)
    {
        if (!menu.Enabled || updating || agentExiting) return;
        updating = true;
        menu.Enabled = false;
        const string title = "爆米花同步 · 检查更新";
        try
        {
            var manager = NewUpdateManager();
            if (!manager.IsInstalled)
            {
                if (MessageBox.Show("此副本从源码运行。打开 GitHub 下载带更新功能的安装版？", title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    TraktClient.OpenBrowser(UpdateRepository + "/releases/latest");
                return;
            }
            var update = manager.UpdatePendingRestart;
            if (update is null)
            {
                menu.Text = "正在检查更新…";
                var available = await manager.CheckForUpdatesAsync();
                if (stopping) return;
                if (available is null)
                {
                    MessageBox.Show($"当前已是最新稳定版（{manager.CurrentVersion}）。", title);
                    return;
                }
                if (MessageBox.Show($"发现 {available.TargetFullRelease.Version}。下载此版本？", title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                menu.Text = "正在下载更新…";
                await manager.DownloadUpdatesAsync(available, cancelToken: exit.Token);
                update = available.TargetFullRelease;
            }
            if (stopping) return;
            if (CannotExit || agentAction is not null)
            {
                MessageBox.Show("更新已就绪。完成当前操作后，从托盘退出并重新启动即可更新。", title);
                return;
            }
            if (MessageBox.Show($"版本 {update.Version} 已就绪。立即重启应用以更新？选择“否”会在下次启动时更新。",
                title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                if (CannotExit || agentAction is not null) return;
                manager.WaitExitThenApplyUpdates(update, silent: false, restart: true);
                Shutdown();
            }
        }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { }
        catch (Exception ex) when (!stopping)
        {
            MessageBox.Show(ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            updating = false;
            if (!stopping) { menu.Text = "检查更新"; menu.Enabled = true; }
        }
    }
}
