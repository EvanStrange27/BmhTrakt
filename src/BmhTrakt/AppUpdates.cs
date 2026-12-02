using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using Velopack;
using Velopack.Sources;
using MessageBox = System.Windows.MessageBox;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    internal static string UpdateRepository => typeof(TrayApp).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(x => x.Key == "UpdateRepository").Value!;

    private async Task CheckUpdatesAsync(ToolStripMenuItem menu)
    {
        if (!menu.Enabled) return;
        menu.Enabled = false;
        const string title = "爆米花同步 · 检查更新";
        try
        {
            var manager = new UpdateManager(new GithubSource(UpdateRepository, null, false));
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
            if (runner.IsBusy || Windows.OfType<Window>().Any(window => window.IsVisible))
            {
                MessageBox.Show("更新已就绪。完成当前操作后，从托盘退出并重新启动即可更新。", title);
                return;
            }
            if (MessageBox.Show($"版本 {update.Version} 已就绪。立即重启应用以更新？选择“否”会在下次启动时更新。",
                title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                if (runner.IsBusy || Windows.OfType<Window>().Any(window => window.IsVisible)) return;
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
            if (!stopping) { menu.Text = "检查更新"; menu.Enabled = true; }
        }
    }
}
