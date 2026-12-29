using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using BmhTrakt;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

internal static class SettingsWindowChecks
{
    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var nested in Find<T>(child)) yield return nested;
    }

    private static double Contrast(Brush a, Brush b)
    {
        static double Luminance(Brush brush)
        {
            var color = ((SolidColorBrush)brush).Color;
            return color.ScR * .2126 + color.ScG * .7152 + color.ScB * .0722;
        }
        double first = Luminance(a), second = Luminance(b);
        return (Math.Max(first, second) + .05) / (Math.Min(first, second) + .05);
    }

    private static void CheckTrayMark(Ui ui, int size, Action<bool, string> check)
    {
        var bounds = new Drawing.Rectangle(3, 2, size, size);
        using var bitmap = new Drawing.Bitmap(size + 6, size + 4);
        using var graphics = Drawing.Graphics.FromImage(bitmap);
        using var item = new Forms.ToolStripMenuItem { Checked = true };
        var renderer = new Ui.MenuRenderer(ui);
        renderer.DrawItemCheck(new Forms.ToolStripItemImageRenderEventArgs(graphics, item, null, bounds));

        bool InMark(int x, int y) => bitmap.GetPixel(bounds.X + x, bounds.Y + y).A > 64;
        var inner = Drawing.Rectangle.Inflate(bounds, -1, -1);
        bool fits = true;
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                if (!inner.Contains(x, y) && bitmap.GetPixel(x, y).A > 0) fits = false;
        check(fits && InMark(size / 6, size / 2) && InMark(size * 2 / 5, size * 7 / 10)
            && InMark(size * 5 / 6, size / 4), $"both strokes of the {size}px tray check fit inside the margin");
    }

    public static void Run(TrayApp app, LocalStore store, Action<bool, string> check)
    {
        CheckPicker(check);
        foreach (bool dark in new[] { false, true })
        {
            var ui = new Ui(dark, false);
            foreach (int size in new[] { 16, 20, 24, 28, 32 }) CheckTrayMark(ui, size, check);
            check(new[] { ui.Text, ui.Muted, ui.AccentText, ui.Success, ui.Warning, ui.Danger }
                .All(text => Contrast(text, ui.Surface) >= 4.5 && Contrast(text, ui.Canvas) >= 4.5)
                && Contrast(ui.OnAccent, ui.Accent) >= 4.5 && Contrast(ui.AccentText, ui.Tint) >= 4.5,
                $"controls and status text keep sufficient contrast (dark={dark})");
        }
        // This is the isolated test store, with no timers, authenticated services or startup events.
        RecentItem[] items = [new("电影", 2024, null, null, 65), new("剧集", 2025, 2, 4, 70)];
        var pending = new PendingMatches(store);
        pending.Observe(items, items);
        var window = app.CreateSettingsWindow();
        var content = (FrameworkElement)window.Content;
        var tabs = Find<TabControl>(window).Single();
        void Select(int index)
        {
            tabs.SelectedIndex = index;
            content.Measure(new Size(444, 510));
            content.Arrange(new Rect(0, 0, 444, 510));
            content.UpdateLayout();
        }
        Select(0);
        check(tabs.Items.Count == 3 && Find<Button>(window).Any(button =>
            AutomationProperties.GetName(button).Contains("复制 Trakt")), "settings expose account setup and callback copy");
        var live = Find<CheckBox>(window).Single(toggle => toggle.Content.ToString()!.Contains("实际双向同步"));
        var draft = new Draft(new(Kind.Movie, 807, "预览测试"), Stars: 8);
        var editor = app.CreateRatingWindow(draft);
        bool DraftOnly() => Find<TextBlock>(editor).Any(text => text.Text.Contains("只会保存草稿"));
        Select(1);
        var scan = Find<Button>(window).Single(b => Equals(b.Content, "立即预览"));
        check(DraftOnly() && live.IsChecked == false, "the report and editor agree on preview mode");
        live.IsChecked = true;
        live.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(!DraftOnly() && Equals(scan.Content, "立即同步"), "switching modes removes the draft-only notice from an open editor");
        live.IsChecked = false;
        live.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(DraftOnly() && Equals(scan.Content, "立即预览") && store.Queue().Count == 0,
            "returning to preview refreshes both windows without creating a job");
        editor.Close();
        var interval = Find<TextBox>(window).Single(input => AutomationProperties.GetName(input).StartsWith("自动检查间隔"));
        var previous = interval.Text;
        interval.Text = "0";
        Find<Button>(window).Single(b => AutomationProperties.GetName(b) == "保存检查间隔")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(store.Get(ScanSchedule.IntervalKey) == previous &&
            Find<TextBlock>(window).Any(text => text.Text.Contains("大于 0")), "invalid intervals remain local and show an inline error");
        Select(2);
        var list = Find<ListBox>(window).Single(b => AutomationProperties.GetName(b) == "待匹配的最近观看条目");
        var link = Find<TextBox>(window).Single(input => AutomationProperties.GetName(input).StartsWith("Trakt 作品链接"));
        link.Text = "123";
        list.SelectedIndex = 1;
        check(list.Items.Count == 2 && link.Text.Length == 0 &&
            Find<TextBlock>(window).Any(text => text.Text.Contains("季号")), "a different title never inherits the previous mapping");
        check(Find<Button>(window).Any(b => Equals(b.Content, "删除")) &&
            Find<ListBox>(window).Any(b => AutomationProperties.GetName(b) == "Trakt 匹配候选") &&
            Find<TextBox>(window).Single(b => AutomationProperties.GetName(b) == "搜索 Trakt 片名").Text == "剧集",
            "recent selection provides title search and a local delete action");
        Ui.ScaleForText(window, 2.25);
        check(window.Width <= SystemParameters.WorkArea.Width && content.LayoutTransform is ScaleTransform { ScaleX: 2.25 },
            "large system text keeps the settings window inside the work area");
        window.Close();
        pending.SetDeleted(items[1].Key, true);
        var deleted = app.CreateSettingsWindow();
        void Click(string label) => Find<Button>(deleted).Single(b => Equals(b.Content, label))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Click("已删除  1");
        check(Find<ListBox>(deleted).Single().SelectedItem is RecentItem { IsEpisode: true },
            "the deleted list has no active candidate search");
        Click("恢复");
        check(pending.Read().Length == 2 && Find<TextBox>(deleted).Any(input =>
            AutomationProperties.GetName(input) == "搜索 Trakt 片名" && input.Text == "剧集"),
            "restoring the last deleted card reopens its candidate picker");
        deleted.Close();
        pending.Observe(items, []);
        var empty = app.CreateSettingsWindow();
        Find<Button>(empty).Single(b => Equals(b.Content, "查看最近观看")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(Find<TabControl>(empty).Single().SelectedIndex == 1, "the empty matching list leads back to the recent report");
        empty.Close();
    }

    private static void CheckPicker(Action<bool, string> check)
    {
        var ui = new Ui();
        var target = ui.Input();
        var late = new TaskCompletionSource<MatchChoice[]>();
        var first = new MatchChoice("https://trakt.tv/shows/11", "Example", "选择季度", 11);
        var second = first with { ShowId = null, Target = first.Target + "/seasons/2" };
        CancellationToken original = default;
        int queries = 0;
        var picker = new MatchPicker(ui, RatingSite.Trakt, target, "Example", (_, stop) =>
        {
            if (++queries == 1) { original = stop; return late.Task; }
            if (queries == 2) return Task.FromResult(new[] { first });
            if (queries == 3) return Task.FromResult(Array.Empty<MatchChoice>());
            throw new IOException();
        }, (_, _) => Task.FromResult(new[] { second }));
        var list = Find<ListBox>(picker).Single();
        WatchUiChecks.WaitOnUi(async () =>
        {
            var earlier = picker.SearchAsync();
            await picker.SearchAsync();
            late.SetResult([second]);
            await earlier;
            check(original.IsCancellationRequested && Equals(((ListBoxItem)list.Items[0]).Tag, first),
                "a late answer never overwrites a newer candidate list");
            list.SelectedIndex = 0;
            check(target.Text == "" && Equals(((ListBoxItem)list.Items[0]).Tag, second),
                "a series opens its directory and does not fill a whole-series link");
            list.SelectedIndex = 0;
            check(target.Text == second.Target, "a season supplies an explicit mapping");
            await picker.SearchAsync();
            check(target.Text == "" && list.Items.Count == 0 && Find<TextBlock>(picker).Any(t => t.Text.Contains("没有找到")),
                "a new search removes stale selection and offers manual input on no results");
            target.Text = "123";
            await picker.SearchAsync();
            check(target.Text == "123" && target.IsEnabled && Find<TextBlock>(picker).Any(t => t.Text.Contains("可重试")),
                "unavailable search leaves a typed mapping untouched");
        });
    }
}
