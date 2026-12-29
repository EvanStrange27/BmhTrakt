using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;

namespace BmhTrakt;

internal static class RatingMatchWindow
{
    public static string? Choose(Window owner, RatingSite site, Media media, McpRatings ratings, CancellationToken stop,
        MatchChoice[] local, bool submitting = false)
    {
        var ui = new Ui();
        var body = ui.Body();
        var heading = ui.Row();
        var icon = ui.ServiceIcon(site.Name(), 26);
        icon.Margin = new Thickness(0, 0, 10, 0);
        heading.Children.Add(icon);
        heading.Children.Add(ui.Label($"匹配 {site.Name()} 条目", 23));
        body.Children.Add(heading);
        body.Children.Add(ui.Label(media.Label, 16));
        var prompt = ui.Label($"{site.Name()} 条目链接");
        var link = ui.Input();
        var picker = new MatchPicker(ui, site, link, media.RatingSearch(),
            (query, ct) => ratings.MatchChoicesAsync(query, media.Kind, ct),
            local: local, height: 174) { Margin = new Thickness(0, 10, 0, 12) };
        body.Children.Add(picker);
        AutomationProperties.SetLabeledBy(link, prompt);
        body.Children.Add(prompt);
        body.Children.Add(link);
        var cancel = ui.Button("取消");
        cancel.IsCancel = true;
        var confirm = ui.Button("核对条目", primary: true);
        confirm.Margin = new Thickness(0, 3, 0, 3);
        confirm.IsEnabled = false;
        var message = ui.Label("", muted: true);
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        body.Children.Add(message);
        var actions = ui.Row();
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        body.Children.Add(actions);
        var window = ui.Window("爆米花同步 · 选择条目", 650, 625, body);
        window.Owner = owner;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        window.ShowInTaskbar = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        bool closed = false;
        string? target = null;
        window.Closed += (_, _) => { closed = true; picker.Cancel(); lifetime.Cancel(); };
        using var registration = stop.Register(() => window.Dispatcher.InvokeAsync(() => { if (!closed) window.Close(); }));

        void ValidateLink()
        {
            bool valid = site.Subject(link.Text.Trim()) is not null;
            confirm.IsEnabled = valid && picker.IsEnabled;
            bool invalid = !valid && !string.IsNullOrWhiteSpace(link.Text);
            message.Foreground = invalid ? ui.Danger : ui.Muted;
            message.Text = invalid ? $"请粘贴有效的 {site.Name()} 官方作品页链接。" :
                valid ? "" : "选择搜索结果，或直接粘贴作品页链接。";
        }
        async Task VerifyAsync()
        {
            if (!confirm.IsEnabled || site.Subject(link.Text.Trim()) is not string url) return;
            picker.Cancel();
            picker.IsEnabled = link.IsEnabled = confirm.IsEnabled = false;
            confirm.Content = "正在核对…";
            message.Text = "";
            try
            {
                var item = await ratings.IdentifyAsync(url, media.Kind, token);
                if (closed) return;
                if (ui.Confirm(window, "确认匹配", $"「{media.Label}」对应以下 {site.Name()} 条目吗？\n\n{item.Label}",
                    submitting ? "确认并继续提交" : "确认匹配", "重新选择"))
                {
                    target = item.Target;
                    window.Close();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (closed) return;
                message.Foreground = ui.Danger;
                message.Text = error.Message;
            }
            finally
            {
                if (!closed)
                {
                    picker.IsEnabled = link.IsEnabled = true;
                    confirm.Content = "核对条目";
                    confirm.IsEnabled = site.Subject(link.Text.Trim()) is not null;
                }
            }
        }
        link.TextChanged += (_, _) => ValidateLink();
        ValidateLink();
        confirm.Click += async (_, _) => await VerifyAsync();
        picker.Accepted += async () => await VerifyAsync();
        link.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || !confirm.IsEnabled) return;
            e.Handled = true;
            await VerifyAsync();
        };
        window.ShowDialog();
        stop.ThrowIfCancellationRequested();
        return target;
    }
}
