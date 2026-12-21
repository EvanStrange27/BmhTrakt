using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace BmhTrakt;

internal sealed record WatchLine(WatchRow Row)
{
    public string Title => Row.Title;
    public string Date => Row.At?.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "日期未知";
    public string Douban => Row.Media?.Kind == Kind.Episode ? "—" : Mark(Row.Douban, Row.DoubanRating, Row.DoubanId);
    public string Trakt => Mark(Row.Trakt, Row.TraktRating, Row.Media?.Key);
    public string Imdb => Mark(Row.Imdb, Row.ImdbRating, Row.ImdbId);
    public string State => Row.Excluded ? "已排除" : Row.Failed ? "同步失败" : Row.Deferred ? "待重试" :
        Row.Review ? "需确认" : Row.Pending ? (Row.NeedsMatch ? "部分待同步" : "待同步") : Row.NeedsMatch ? "待匹配" :
        Row.Group ? (Row.Media is null ? "已选季度" : "查看单集") : "已同步";
    public string Info => Row.Detail;
    private static string Mark(bool watched, int? rating, string? id) =>
        watched ? (rating.HasValue ? $"✓  {rating} 星" : "✓  已看") : id is null ? "待匹配" : "未标记";
}

internal sealed partial class WatchWindow : Window
{
    private readonly Ui ui = new();
    private readonly WatchController sync;
    private readonly Action settings;
    private readonly Dictionary<string, TextBlock> totals = new();
    private readonly Dictionary<string, (Button Button, string Title)> tabs = new();
    private readonly Dictionary<string, (Button Button, Border Card, TextBlock Hint)> sources = new();
    private string sourceFilter = "all", kindFilter = "all";
    private WatchRow[] visible = [];
    private readonly TextBox search;
    private readonly DataGrid table;
    private readonly DockPanel layout;
    private readonly TextBlock message, empty, detail, footer, signingIn;
    private readonly ProgressBar progress;
    private readonly Button scan, apply, pause, match, exclude, options, retry, selected, episodes, restore, type;
    private WatchView? displayed;
    private string filter = "all";

    public WatchWindow(WatchController controller, Action openSettings)
    {
        sync = controller;
        settings = openSettings;
        Title = "BmhTrakt · 跨平台同步";
        Width = Math.Min(1070, SystemParameters.WorkArea.Width);
        Height = Math.Min(770, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(838, Width);
        MinHeight = Math.Min(560, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        Background = ui.Canvas;
        Foreground = ui.Text;
        layout = new DockPanel { Margin = new Thickness(24, 18, 24, 16) };
        signingIn = ui.Label("", 16, muted: true);
        signingIn.HorizontalAlignment = HorizontalAlignment.Center;
        signingIn.VerticalAlignment = VerticalAlignment.Center;
        Content = new Grid { Children = { layout, signingIn } };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        var heading = new DockPanel();
        top.Children.Add(heading);
        var actions = ui.Row();
        DockPanel.SetDock(actions, Dock.Right);
        heading.Children.Add(actions);
        heading.Children.Add(ui.Label("跨平台同步", 26));
        scan = ui.Button("扫描全部记录", (_, _) => sync.Start());
        scan.ToolTip = "重新读取三个平台的观看记录，只更新本地预览。";
        options = ui.Button("同步设置", (_, _) => Options());
        pause = ui.Button("暂停", (_, _) => sync.Cancel());
        apply = ui.Button("同步全部待处理", (_, _) => Review(visible), true);
        type = ui.Button("全部类型 ▾");
        var menu = new ContextMenu { PlacementTarget = type, Placement = PlacementMode.Bottom };
        foreach (var (key, name) in new[] { ("all", "全部类型"), ("movie", "电影"), ("episode", "单集"),
                     ("season", "季度"), ("unknown", "未分类") })
        {
            var item = new MenuItem { Header = name };
            item.Click += (_, _) => { kindFilter = key; type.Content = name + " ▾"; Filter(); };
            menu.Items.Add(item);
        }
        type.Click += (_, _) => menu.IsOpen = true;
        actions.Children.Add(type);
        actions.Children.Add(ui.Button("历史", (_, _) => History()));
        actions.Children.Add(options);
        actions.Children.Add(scan);
        actions.Children.Add(pause);
        actions.Children.Add(apply);

        var cards = new UniformGrid { Columns = 3, Margin = new Thickness(-5, 8, -5, 6) };
        foreach (var (id, name) in new[] { ("douban", "豆瓣"), ("trakt", "Trakt"), ("imdb", "IMDb") })
        {
            var panel = new DockPanel();
            var count = ui.Label("未扫描", 18);
            count.HorizontalAlignment = HorizontalAlignment.Right;
            var icon = ui.ServiceIcon(name, 26);
            icon.Margin = new Thickness(0, 0, 10, 0);
            panel.Children.Add(icon);
            var label = ui.Label(name, 16);
            label.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(label);
            var filterHint = ui.Label("筛选", 12, muted: true);
            filterHint.VerticalAlignment = VerticalAlignment.Center;
            filterHint.Margin = new Thickness(10, 0, 0, 0);
            panel.Children.Add(filterHint);
            panel.Children.Add(count);
            totals[name] = count;
            var card = ui.Card(panel);
            card.Margin = new Thickness(5, 2, 5, 2);
            card.Padding = new Thickness(15, 10, 15, 10);
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            var target = new Button
            {
                Content = card, Cursor = Cursors.Hand,
                Template = new ControlTemplate(typeof(Button)) { VisualTree = presenter },
                ToolTip = $"只看{name}已标记的作品和由此展开的单集，再次点击取消筛选。"
            };
            AutomationProperties.SetName(target, $"筛选{name}已看");
            target.Click += (_, _) => { sourceFilter = sourceFilter == id ? "all" : id; Filter(); };
            sources[id] = (target, card, filterHint);
            cards.Children.Add(target);
        }
        top.Children.Add(cards);

        var tools = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        tools.ColumnDefinitions.Add(new() { Width = new GridLength(4, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new() { MinWidth = 140 });
        var buttons = ui.Row();
        foreach (var (key, label) in new[] { ("all", "全部"), ("pending", "待同步"), ("review", "需确认"), ("match", "待匹配"),
            ("failed", "失败"), ("deferred", "待重试"), ("excluded", "排除"), ("done", "已同步") })
        {
            var b = ui.Button(label, (_, _) => { filter = key; Filter(); });
            b.Margin = new Thickness(0, 0, 5, 0);
            tabs[key] = (b, label);
            buttons.Children.Add(b);
        }
        tabs["pending"].Button.ToolTip = "还有操作未完成，包括需确认、失败和待重试的记录。";
        tabs["failed"].Button.ToolTip = "已尝试同步，但核对、写入或回读时出错。选中作品查看原因。";
        tabs["deferred"].Button.ToolTip = "目标平台暂停访问后暂未执行的任务。恢复后可点「继续未完成」。";
        tools.Children.Add(new Viewbox
        {
            Child = buttons, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left
        });
        var find = new Grid { Margin = new Thickness(6, 0, 0, 0) };
        Grid.SetColumn(find, 1);
        search = ui.Input();
        search.Margin = new Thickness(0, 4, 0, 4);
        var hint = ui.Label("搜索片名或编号", muted: true);
        hint.TextWrapping = TextWrapping.NoWrap;
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(9, 0, 0, 0);
        find.Children.Add(search);
        find.Children.Add(hint);
        AutomationProperties.SetName(search, "搜索片名或编号");
        tools.Children.Add(find);
        top.Children.Add(tools);
        progress = new ProgressBar { Height = 3, Foreground = ui.Accent, Background = ui.Border };
        top.Children.Add(progress);

        var bottom = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        detail = ui.Label("");
        detail.MaxHeight = 46;
        detail.TextTrimming = TextTrimming.CharacterEllipsis;
        bottom.Children.Add(detail);
        var edit = ui.Row();
        selected = ui.Button("同步选中", (_, _) => Review(sync.View?.IncludeEpisodes(Selection()) ?? []));
        selected.ToolTip = apply.ToolTip = "使用本地预览，只访问确认写入的目标平台。若来源有变化，请先扫描全部记录。";
        match = ui.Button("校对匹配", (_, _) => MatchSelection());
        exclude = ui.Button("排除", (_, _) =>
        {
            var rows = Selection();
            sync.Exclude(rows, !rows.All(r => r.Excluded));
        });
        retry = ui.Button("继续未完成", (_, _) =>
        {
            if (sync.View is not { } v) return;
            Review(v.Rows, onlyQueue: true);
        });
        retry.ToolTip = "核对上次已确认但未完成的全部操作，不受当前筛选影响。只访问本次勾选的目标平台。";
        edit.Children.Add(selected);
        edit.Children.Add(match);
        edit.Children.Add(exclude);
        edit.Children.Add(retry);
        episodes = ui.Button("核对单集", (_, _) => sync.Start(episodesOnly: true));
        episodes.ToolTip = "使用已有预览，只查 IMDb 单集目录，不重读三端历史。";
        edit.Children.Add(episodes);
        edit.Children.Add(ui.Button("连接与登录", (_, _) => settings()));
        bottom.Children.Add(edit);
        message = ui.Label("");
        message.MaxHeight = 48;
        footer = ui.Label("", 13, muted: true);
        bottom.Children.Add(message);
        bottom.Children.Add(footer);

        table = CreateTable();
        var middle = new Grid();
        middle.Children.Add(table);
        empty = ui.Label("", 15, muted: true);
        empty.TextAlignment = TextAlignment.Center;
        empty.IsHitTestVisible = false;
        restore = ui.Button("恢复上次预览", (_, _) => sync.Restore(), true);
        restore.Margin = new Thickness(0, 14, 0, 0);
        restore.HorizontalAlignment = HorizontalAlignment.Center;
        middle.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { empty, restore }
        });
        layout.Children.Add(middle);
        table.SelectionChanged += (_, _) => SelectionChanged();
        table.MouseDoubleClick += (_, e) =>
        {
            if (match.IsEnabled && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(table, source) is DataGridRow) MatchSelection();
        };
        search.TextChanged += (_, _) =>
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Filter();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            { search.Focus(); search.SelectAll(); e.Handled = true; }
        };
        sync.Changed += Refresh;
        sync.Progress += ShowProgress;
        Closed += (_, _) => { sync.Changed -= Refresh; sync.Progress -= ShowProgress; };
        Refresh();
    }

    private DataGrid CreateTable()
    {
        var grid = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserReorderColumns = false, CanUserResizeRows = false, RowHeight = 39, ColumnHeaderHeight = 36,
            EnableRowVirtualization = true, SelectionMode = DataGridSelectionMode.Extended,
            HeadersVisibility = DataGridHeadersVisibility.Column, Background = ui.Surface, Foreground = ui.Text,
            RowBackground = ui.Surface, BorderBrush = ui.Border, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            HorizontalGridLinesBrush = ui.Border, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        AutomationProperties.SetName(grid, "观看记录差异");
        var style = new Style(typeof(DataGridColumnHeader));
        style.Setters.Add(new Setter(BackgroundProperty, ui.Canvas));
        style.Setters.Add(new Setter(ForegroundProperty, ui.Muted));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(11, 0, 0, 0)));
        style.Setters.Add(new Setter(FontSizeProperty, 13d));
        grid.ColumnHeaderStyle = style;
        var text = new Style(typeof(TextBlock));
        text.Setters.Add(new Setter(VerticalAlignmentProperty, VerticalAlignment.Center));
        text.Setters.Add(new Setter(MarginProperty, new Thickness(10, 0, 6, 0)));
        text.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
        text.Setters.Add(new Setter(ToolTipProperty, new Binding(nameof(WatchLine.Info))));
        var state = new Style(typeof(TextBlock), text);
        state.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
        if (!SystemParameters.HighContrast)
        {
            bool dark = ui.Surface is SolidColorBrush fill && fill.Color.R < 128;
            foreach (var (name, color) in new (string, Brush)[]
            {
                ("已排除", ui.Muted), ("已同步", dark ? Brushes.LightGreen : Brushes.SeaGreen),
                ("待匹配", dark ? Brushes.Gold : Brushes.SaddleBrown),
                ("需确认", dark ? Brushes.Gold : Brushes.SaddleBrown),
                ("部分待同步", dark ? Brushes.Gold : Brushes.SaddleBrown),
                ("待重试", dark ? Brushes.LightSkyBlue : Brushes.SteelBlue),
                ("待同步", dark ? Brushes.Plum : ui.Accent), ("同步失败", dark ? Brushes.Salmon : Brushes.Firebrick)
            })
            {
                var trigger = new DataTrigger { Binding = new Binding(nameof(WatchLine.State)), Value = name };
                trigger.Setters.Add(new Setter(TextBlock.ForegroundProperty, color));
                state.Triggers.Add(trigger);
            }
            var highlight = new DataTrigger
            {
                Binding = new Binding("IsSelected") { RelativeSource = new(RelativeSourceMode.FindAncestor, typeof(DataGridRow), 1) },
                Value = true
            };
            highlight.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding("Foreground")
                { RelativeSource = new(RelativeSourceMode.FindAncestor, typeof(DataGridCell), 1) }));
            state.Triggers.Add(highlight);
        }
        foreach (var (title, field, size) in new[] { ("作品", "Title", 0), ("豆瓣", "Douban", 94),
            ("Trakt", "Trakt", 94), ("IMDb", "Imdb", 94), ("标记日期", "Date", 115), ("同步状态", "State", 118) })
            grid.Columns.Add(new DataGridTextColumn
            {
                Header = title, Binding = new Binding(field), ElementStyle = field == "State" ? state : text,
                Width = size == 0 ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(size),
                MinWidth = size == 0 ? 210 : 80
            });
        return grid;
    }

    private void Refresh()
    {
        signingIn.Visibility = sync.SigningIn ? Visibility.Visible : Visibility.Collapsed;
        if (sync.SigningIn)
        {
            layout.Visibility = Visibility.Hidden;
            signingIn.Text = sync.Message;
            return;
        }
        var v = sync.View;
        bool resumed = layout.Visibility == Visibility.Hidden && displayed is not null && ReferenceEquals(displayed, v);
        layout.Visibility = Visibility.Visible;
        if (displayed is not null && displayed.Snapshot.Accounts != v?.Snapshot.Accounts)
        {
            search.Clear();
            filter = sourceFilter = kindFilter = "all";
            type.Content = "全部类型 ▾";
        }
        displayed = v;
        bool recover = v is null && sync.CanRestore;
        totals["Trakt"].Text = Count(v?.Snapshot.Trakt.Count);
        totals["豆瓣"].Text = Count(v?.Snapshot.Douban.Count);
        totals["IMDb"].Text = Count(v?.Snapshot.Imdb.Count);
        string Count(int? count) => count.HasValue ? $"{count:N0} 条" :
            sync.Restoring ? "核验中" : recover ? "待核验" : "未扫描";
        scan.Visibility = sync.Busy ? Visibility.Collapsed : Visibility.Visible;
        pause.Visibility = sync.Busy ? Visibility.Visible : Visibility.Collapsed;
        apply.Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
        restore.Visibility = recover ? Visibility.Visible : Visibility.Collapsed;
        scan.Background = v is null && !recover ? ui.Accent : ui.Surface;
        scan.Foreground = v is null && !recover ? Brushes.White : ui.Text;
        options.IsEnabled = v is not null && !sync.Busy;
        episodes.IsEnabled = v is not null && !sync.Busy;
        episodes.Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
        retry.IsEnabled = !sync.Busy && sync.Live && v is not null && v.Journal.Approved.Count > 0;
        progress.IsIndeterminate = sync.Busy;
        footer.Text = recover || sync.Restoring ? "恢复只核对登录账号，不重新读取观看历史。" :
            v is null ? "先登录三个账号，再扫描观看记录。首次扫描只生成预览。" :
            $"上次扫描 {v.Snapshot.At.ToLocalTime():MM-dd HH:mm}    ·    " +
            (v.Journal.Paused && v.Journal.Options.Automatic ? "自动同步已暂停" : v.Journal.Options.Automatic
                ? $"自动同步每 {v.Journal.Options.Minutes} 分钟" : "自动同步已关闭") +
            (v.Journal.Options.Ratings ? "    ·    补齐未评星级" : "    ·    只同步已看") +
            (v.Journal.Options.Private ? "    ·    豆瓣新增仅自己可见" : "    ·    豆瓣新增可公开") +
            (!sync.Live ? "    ·    预览模式" : "");
        ShowProgress();
        // The saved observation did not change during login. Keep the current
        // selection, sort order, search and scroll position on the same profile.
        if (!resumed) Filter();
        else
        {
            apply.IsEnabled = sync.Live && !sync.Busy && visible.Any(row => row.Pending);
            SelectionChanged();
        }
    }

    private void ShowProgress()
    {
        message.Text = sync.Message.Length > 0 ? sync.Message : sync.View is null ?
            "扫描只读取记录。确认前不会修改平台账号。" :
            "手动同步使用本地预览，只访问勾选的目标平台。若来源有变化，请先扫描全部记录。";
        message.ToolTip = message.Text;
    }

    private void Filter()
    {
        var term = search.Text.Trim();
        var view = sync.View;
        foreach (var (id, entry) in sources)
        {
            bool active = id == sourceFilter;
            entry.Button.IsEnabled = view is not null;
            entry.Card.BorderBrush = active ? ui.Accent : ui.Border;
            entry.Hint.Text = view is null ? "" : active ? "已选 ×" : "筛选";
            entry.Hint.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        var scoped = (view?.Rows ?? []).Where(row => WatchController.InScope(row, sourceFilter, kindFilter) &&
            (term.Length == 0 || SearchMatches(view!.Snapshot, row, term))).ToArray();
        tabs["review"].Button.Visibility = view?.Rows.Any(r => r.Review) == true ? Visibility.Visible : Visibility.Collapsed;
        tabs["deferred"].Button.Visibility = view?.Rows.Any(r => r.Deferred && !r.Excluded) == true ? Visibility.Visible : Visibility.Collapsed;
        if (tabs[filter].Button.Visibility == Visibility.Collapsed) filter = "all";
        foreach (var (id, tab) in tabs)
        {
            tab.Button.Content = view is null ? tab.Title : $"{tab.Title} {scoped.Count(row => WatchController.Matches(row, id))}";
            tab.Button.Background = filter == id ? ui.Accent : ui.Surface;
            tab.Button.Foreground = filter == id ? Brushes.White : ui.Text;
        }
        visible = scoped.Where(row => WatchController.Matches(row, filter)).ToArray();
        apply.IsEnabled = sync.Live && !sync.Busy && visible.Any(row => row.Pending);
        apply.Content = sourceFilter == "all" && kindFilter == "all" && filter == "all" && term.Length == 0 ?
            "同步全部待处理" : "同步筛选结果";
        var lines = visible.Select(row => new WatchLine(row)).ToArray();
        table.ItemsSource = lines;
        empty.Visibility = lines.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        empty.Text = sync.View is not null ? "没有符合条件的记录" :
            sync.Restoring ? "正在核对登录账号…" :
            sync.CanRestore ? "本机保留了之前的预览\n核对账号后即可继续查看" :
            sync.Busy ? "正在读取三个平台的观看记录…" :
            "从豆瓣、Trakt 和 IMDb 汇总已看记录\n\n点击右上角「扫描全部记录」查看差异";
        SelectionChanged();
    }

    internal static bool SearchMatches(WatchSnapshot snapshot, WatchRow row, string term)
    {
        bool Has(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        if (Has(row.Title) || Has(row.Key) || Has(row.DoubanId) || Has(row.ImdbId)) return true;
        if (row.DoubanId is string db && Has(snapshot.Douban.GetValueOrDefault(db)?.Title)) return true;
        return row.ImdbId is string id && snapshot.Imdb.TryGetValue(id, out var title) &&
            (Has(title.Title) || Has(title.Original) || Has(title.Show));
    }

    private WatchRow[] Selection() => table.SelectedItems.Cast<WatchLine>().Select(line => line.Row).ToArray();

    private void SelectionChanged()
    {
        var rows = Selection();
        bool allowed = !sync.Busy && rows.Length != 0;
        var expanded = rows.Length == 0 ? rows : sync.View?.IncludeEpisodes(rows) ?? rows;
        var added = expanded.Length - rows.Length;
        exclude.Content = rows.Length > 0 && rows.All(r => r.Excluded) ? "恢复" : "排除";
        exclude.IsEnabled = allowed;
        selected.IsEnabled = allowed && sync.Live && expanded.Any(row => row.Pending);
        match.IsEnabled = allowed && rows.Length == 1;
        detail.Text = rows.Length switch
        {
            0 => "选中作品查看操作详情。按住 Ctrl 或 Shift 可多选，双击校对匹配。",
            1 => rows[0].Title + "    ·    " + (rows[0].Detail is { Length: > 0 } label ? label : rows[0].Reason),
            _ => $"选中 {rows.Length} 行，共 {expanded.Where(r => r.Pending).Sum(r => r.Tasks.Count)} 项待提交操作"
        };
        if (added > 0) detail.Text += $"    ·    同步选中时包含 {added} 条缺失单集";
        detail.ToolTip = detail.Text;
    }
}
