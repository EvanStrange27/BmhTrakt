using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private void NotifyRatingMatch(RatingSite site, Media media, string? account)
    {
        var key = $"rating-match-notified:{account}:{site}:{media.Key}";
        if (store.Get(key) == "1") return;
        if (ShowSyncNotice($"r{(int)site}{(int)media.Kind}-{media.Id}", $"{site.Name()} 评分条目待匹配",
            media.Label, "打开评分", "rate", media.Key)) store.Set(key, "1");
    }

    private void NotifyMatches()
    {
        var fresh = runner.Mappings.Read().Where(match => !match.Notified).ToArray();
        if (fresh.Length == 0) return;
        var sample = string.Join("、", fresh.Take(2).Select(match => match.Item.Display));
        if (fresh.Length > 2) sample += "等";
        if (ShowSyncNotice("matches", $"有 {fresh.Length} 个条目待匹配", sample, "去匹配", "match", fresh[0].Item.Key))
            runner.Mappings.MarkNotified(fresh);
    }

    private void ObserveIncident(string area, SyncHealth signal)
    {
        if (signal == SyncHealth.Unknown) return;
        var key = "notice_incident:" + area;
        var previous = store.GetJson<SyncIncident>(key) ?? new();
        var (state, issue, recovery) = previous.Observe(signal);
        if (issue)
        {
            bool sent = signal switch
            {
                SyncHealth.AuthorizationRequired => ShowSyncNotice("trakt", "Trakt 需要授权",
                    "打开账号面板连接 Trakt。待同步记录已保留。", "去授权", "account"),
                SyncHealth.SourceFailure => ShowSyncNotice("source", "暂时读不到爆米花播放记录",
                    "连续两次读取失败，可打开设置核对客户端路径和读取状态。", "查看设置", "source"),
                _ => ShowSyncNotice("trakt", "Trakt 同步稍后重试",
                    "连续两次同步失败。打开面板可查看原因，待发记录仍在队列中。", "查看同步", "sync")
            };
            if (sent) state = state with { Notified = true };
        }
        else if (recovery)
        {
            string title = area == "source" ? "已恢复读取爆米花" : "Trakt 连接已恢复";
            if (!ShowSyncNotice(area, title, "可以在同步面板查看最新状态。", "查看同步", "sync")) return;
        }
        if (state != previous) store.SetJson(key, state);
    }

    private static bool ShowSyncNotice(string tag, string title, string body, string button, string action, string? id = null)
    {
        var builder = new AppNotificationBuilder().AddArgument("action", action).AddText(title).AddText(body);
        var activate = new AppNotificationButton(button).AddArgument("action", action);
        if (id is not null)
        {
            builder.AddArgument("id", id);
            activate.AddArgument("id", id);
        }
        var notification = builder.AddButton(activate).BuildNotification();
        notification.Tag = tag;
        notification.Group = "sync";
        return TryShowNotification(notification);
    }

    private static bool TryShowNotification(AppNotification notification)
    {
        try
        {
            AppNotificationManager.Default.Show(notification);
            return true;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException)
        {
            Trace.TraceWarning("Windows notification could not be posted: {0}", error.Message);
            return false;
        }
    }
}
