using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace BmhTrakt;

internal static class RatingMatchWindow
{
    public static string? Choose(Window owner, RatingSite site, Media media, McpRatings ratings, CancellationToken stop,
        bool submitting = false)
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
        var toolbar = new DockPanel { Margin = new Thickness(0, 10, 0, 12) };
        var query = ui.Input(media.RatingSearch());
        var field = ui.Search(query, "搜索片名");
        var search = ui.Button("搜索");
        search.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(search, Dock.Right);
        toolbar.Children.Add(search);
        toolbar.Children.Add(field);
        body.Children.Add(toolbar);
        var results = new ListBox { Height = 174 };
        ScrollViewer.SetHorizontalScrollBarVisibility(results, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(results, "搜索结果");
        var empty = ui.Label("正在搜索…", muted: true);
        empty.TextAlignment = TextAlignment.Center;
        empty.VerticalAlignment = VerticalAlignment.Center;
        empty.IsHitTestVisible = false;
        body.Children.Add(new Grid { Margin = new Thickness(0, 0, 0, 12), Children = { results, empty } });
        var prompt = ui.Label($"{site.Name()} 条目链接");
        var link = ui.Input();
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
        window.Closed += (_, _) => { closed = true; lifetime.Cancel(); };
        using var registration = stop.Register(() => window.Dispatcher.InvokeAsync(() => { if (!closed) window.Close(); }));

        void ValidateLink()
        {
            bool valid = site.Subject(link.Text.Trim()) is not null;
            confirm.IsEnabled = valid && field.IsEnabled;
            bool invalid = !valid && !string.IsNullOrWhiteSpace(link.Text);
            message.Foreground = invalid ? ui.Danger : ui.Muted;
            message.Text = invalid ? $"请粘贴有效的 {site.Name()} 官方作品页链接。" :
                valid ? "" : "选择搜索结果，或直接粘贴作品页链接。";
        }
        async Task RunAsync(bool verifying, Func<Task> action)
        {
            if (!field.IsEnabled || (!verifying && !search.IsEnabled)) return;
            field.IsEnabled = search.IsEnabled = confirm.IsEnabled = false;
            results.IsEnabled = link.IsEnabled = !verifying;
            if (verifying) confirm.Content = "正在核对…";
            try { await action(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (closed) return;
                if (!verifying) empty.Text = "搜索失败，可重试或直接粘贴链接。";
                message.Foreground = ui.Danger;
                message.Text = error.Message;
            }
            finally
            {
                if (!closed)
                {
                    field.IsEnabled = results.IsEnabled = link.IsEnabled = true;
                    search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
                    confirm.Content = "核对条目";
                    confirm.IsEnabled = site.Subject(link.Text.Trim()) is not null;
                }
            }
        }

        Task SearchAsync() => RunAsync(false, async () =>
        {
            if (results.SelectedItem is not null) link.Clear();
            results.Items.Clear();
            empty.Visibility = Visibility.Visible;
            empty.Text = "正在搜索…";
            ValidateLink();
            var found = await ratings.SearchAsync(query.Text.Trim(), token);
            if (closed) return;
            if (found.Count == 0) empty.Text = "没有找到条目，请尝试其他片名。";
            else empty.Visibility = Visibility.Collapsed;
            foreach (var candidate in found)
            {
                var label = ui.Label(candidate.Title, 15);
                label.Margin = new Thickness(0);
                var detail = string.Join(" · ", new[] { candidate.Year, candidate.Type }.Where(s => s.Length > 0));
                if (detail.Length > 0) label.Inlines.Add(new Run("    " + detail) { Foreground = ui.Muted, FontSize = 13 });
                var item = new ListBoxItem { Content = label, Tag = candidate, ToolTip = candidate.Target };
                AutomationProperties.SetName(item, candidate.Label);
                item.MouseDoubleClick += async (_, _) => await VerifyAsync();
                results.Items.Add(item);
            }
        });

        results.SelectionChanged += (_, _) =>
        {
            if (results.SelectedItem is ListBoxItem { Tag: RatingCandidate candidate }) link.Text = candidate.Target;
        };
        link.TextChanged += (_, _) =>
        {
            if (results.SelectedItem is ListBoxItem { Tag: RatingCandidate candidate } && candidate.Target != link.Text)
                results.SelectedItem = null;
            ValidateLink();
        };

        Task VerifyAsync() => RunAsync(true, async () =>
        {
            if (site.Subject(link.Text.Trim()) is not string url) return;
            message.Text = "";
            var item = await ratings.IdentifyAsync(url, media.Kind, token);
            if (closed) return;
            if (ui.Confirm(window, "确认匹配", $"「{media.Label}」对应以下 {site.Name()} 条目吗？\n\n{item.Label}",
                    submitting ? "确认并继续提交" : "确认匹配", "重新选择"))
            {
                target = item.Target;
                window.Close();
            }
        });
        search.Click += async (_, _) => await SearchAsync();
        query.TextChanged += (_, _) => search.IsEnabled = !string.IsNullOrWhiteSpace(query.Text);
        confirm.Click += async (_, _) => await VerifyAsync();
        window.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (query.IsKeyboardFocused && search.IsEnabled) { e.Handled = true; await SearchAsync(); }
            else if ((results.IsKeyboardFocusWithin || link.IsKeyboardFocused) && confirm.IsEnabled)
            { e.Handled = true; await VerifyAsync(); }
        };
        window.Loaded += async (_, _) => await SearchAsync();
        window.ShowDialog();
        stop.ThrowIfCancellationRequested();
        return target;
    }
}
