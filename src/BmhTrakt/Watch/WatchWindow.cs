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
        Row.MatchDeleted ? "已删除待匹配" : Row.Group ? (Row.Media is null ? "已选季度" : "查看单集") : "已同步";
    public string Info => string.Join("\n", new[] { Title, Row.Detail }.Where(s => s.Length > 0));
    private string Mark(bool watched, int? rating, string? id) =>
        watched ? (rating.HasValue ? $"✓  {rating} 星" : "✓  已看") : id is not null ? "未标记" :
            Row.MatchDeleted ? "—" : "待匹配";
}

internal sealed partial class WatchWindow : Window
{
    private readonly Ui ui = new();
    private readonly WatchController sync;
    private readonly Dictionary<string, TextBlock> totals = new();
    private readonly Dictionary<string, (Button Button, string Title)> tabs = new();
    private readonly Dictionary<string, (Button Button, TextBlock Hint)> sources = new();
    private string sourceFilter = "all", kindFilter = "all";
    private WatchRow[] visible = [];
    private readonly TextBox search;
    private readonly DataGrid table;
    private readonly DockPanel layout, filters, edits;
    private readonly Grid find;
    private readonly StackPanel toolbar, emptyActions;
    private readonly TextBlock message, empty, emptyIcon, emptyNote, detail, footer, signingIn;
    private readonly ProgressBar progress;
    private readonly Button scan, apply, pause, match, deleteMatch, exclude, options, retry, selected, episodes, restore, reset, connect;
    private readonly ComboBox type;
    private WatchView? displayed;
    private bool resetting;
    private string filter = "all";

    public WatchWindow(WatchController controller, Action openSettings)
    {
        sync = controller;
        Title = "爆米花同步 · 跨平台同步";
        Width = Math.Min(1070, SystemParameters.WorkArea.Width);
        Height = Math.Min(770, SystemParameters.WorkArea.Height);
        MinWidth = Math.Min(838, Width);
        MinHeight = Math.Min(560, Height);
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ui.Apply(this);
        layout = new DockPanel { Margin = new Thickness(22, 16, 22, 12) };
        signingIn = ui.Label("", 16, muted: true);
        signingIn.HorizontalAlignment = HorizontalAlignment.Center;
        signingIn.VerticalAlignment = VerticalAlignment.Center;
        Content = new Grid { Children = { layout, signingIn } };
        var top = new StackPanel();
        DockPanel.SetDock(top, Dock.Top);
        layout.Children.Add(top);
        var heading = new DockPanel();
        top.Children.Add(heading);
        toolbar = ui.Row();
        toolbar.Margin = new Thickness(8, 0, -8, 0);
        DockPanel.SetDock(toolbar, Dock.Right);
        heading.Children.Add(toolbar);
        var title = ui.Label("跨平台同步", 26);
        title.VerticalAlignment = VerticalAlignment.Center;
        title.Margin = new Thickness(0, 0, 20, 0);
        heading.Children.Add(title);
        search = ui.Input();
        find = ui.Search(search, "搜索片名或编号");
        find.Width = 196;
        find.HorizontalAlignment = HorizontalAlignment.Right;
        find.VerticalAlignment = VerticalAlignment.Center;
        search.ToolTip = "搜索片名或编号 (Ctrl+F)";
        heading.Children.Add(find);
        scan = ui.Button("扫描全部记录", (_, _) => sync.Start());
        scan.ToolTip = "重新读取三个平台的观看记录，只更新本地预览。";
        options = ui.Button("同步设置", (_, _) => Options());
        pause = ui.Button("暂停", (_, _) => sync.Cancel());
        apply = ui.Button("同步全部待处理", (_, _) => Review(visible), true);
        toolbar.Children.Add(ui.Button("历史", (_, _) => History()));
        toolbar.Children.Add(options);
        toolbar.Children.Add(scan);
        toolbar.Children.Add(pause);
        toolbar.Children.Add(apply);

        var cards = new UniformGrid { Columns = 3, Margin = new Thickness(-6, 14, -6, 10) };
        foreach (var (id, name) in new[] { ("douban", "豆瓣"), ("trakt", "Trakt"), ("imdb", "IMDb") })
        {
            var panel = new DockPanel();
            var count = ui.Label("未扫描", 18);
            count.HorizontalAlignment = HorizontalAlignment.Right;
            var icon = ui.ServiceIcon(name, 25);
            icon.Margin = new Thickness(0, 0, 10, 0);
            panel.Children.Add(icon);
            var label = ui.Label(name, 16);
            label.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(label);
            var filterHint = ui.Symbol("\uE71C", 13);
            filterHint.VerticalAlignment = VerticalAlignment.Center;
            filterHint.Margin = new Thickness(10, 0, 0, 0);
            panel.Children.Add(filterHint);
            panel.Children.Add(count);
            totals[name] = count;
            var target = ui.Button("");
            // The counts remain readable while filtering is unavailable.
            target.Opacity = 1;
            target.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            target.Content = panel;
            target.Margin = new Thickness(6, 0, 6, 0);
            target.Padding = new Thickness(15, 10, 15, 10);
            target.ToolTip = $"只看{name}已标记的作品和由此展开的单集，再次点击取消筛选。";
            AutomationProperties.SetName(target, $"筛选{name}已看");
            target.Click += (_, _) => { sourceFilter = sourceFilter == id ? "all" : id; Filter(); };
            sources[id] = (target, filterHint);
            cards.Children.Add(target);
        }
        top.Children.Add(cards);

        filters = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var kinds = new[] { ("all", "全部类型"), ("movie", "电影"), ("episode", "单集"),
            ("season", "季度"), ("unknown", "未分类") };
        type = new ComboBox
        {
            ItemsSource = kinds.Select(item => item.Item2).ToArray(), SelectedIndex = 0,
            MinWidth = 106, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
        };
        AutomationProperties.SetName(type, "作品类型");
        DockPanel.SetDock(type, Dock.Right);
        filters.Children.Add(type);
        var buttons = new WrapPanel();
        foreach (var (key, label) in new[] { ("all", "全部"), ("pending", "待同步"), ("review", "需确认"), ("match", "待匹配"),
            ("failed", "失败"), ("deferred", "待重试"), ("excluded", "排除"), ("deleted", "已删除"), ("done", "已同步") })
        {
            var b = ui.Button(label, (_, _) => { filter = key; Filter(); });
            b.Margin = new Thickness(0, 1, 3, 1);
            b.Padding = new Thickness(8, 4, 8, 4);
            tabs[key] = (b, label);
            buttons.Children.Add(b);
        }
        tabs["pending"].Button.ToolTip = "还有操作未完成，包括需确认、失败和待重试的记录。";
        tabs["deleted"].Button.ToolTip = "从待匹配列表删除的条目，可选中后恢复。";
        tabs["failed"].Button.ToolTip = "已尝试同步，但核对、写入或回读时出错。选中作品查看原因。";
        tabs["deferred"].Button.ToolTip = "目标平台暂停访问后暂未执行的任务。恢复后可点「继续未完成」。";
        filters.Children.Add(buttons);
        top.Children.Add(filters);
        progress = new ProgressBar { Height = 3, Foreground = ui.Accent, Background = ui.Border, BorderThickness = new Thickness(0) };
        AutomationProperties.SetName(progress, "跨平台同步进度");
        top.Children.Add(progress);

        var bottom = new StackPanel { Margin = new Thickness(0, 9, 0, 0) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(bottom);
        detail = ui.Label("");
        bottom.Children.Add(new ScrollViewer
        {
            Content = detail, MaxHeight = 48, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        edits = new DockPanel { Margin = new Thickness(0, 0, -8, 2) };
        var selection = new WrapPanel { Margin = new Thickness(0, 4, 0, 4) };
        var tools = ui.Row();
        tools.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(tools, Dock.Right);
        edits.Children.Add(tools);
        edits.Children.Add(selection);
        selected = ui.Button("同步选中", (_, _) => Review(sync.View?.IncludeEpisodes(Selection()) ?? []));
        selected.ToolTip = apply.ToolTip = "使用本地预览，只访问确认写入的目标平台。若来源有变化，请先扫描全部记录。";
        match = ui.Button("校对匹配", (_, _) => MatchSelection());
        deleteMatch = ui.Button("删除待匹配", (_, _) => ToggleDeleted());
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
        selection.Children.Add(selected);
        selection.Children.Add(match);
        selection.Children.Add(exclude);
        selection.Children.Add(deleteMatch);
        tools.Children.Add(retry);
        episodes = ui.Button("核对单集", (_, _) => sync.Start(episodesOnly: true));
        episodes.ToolTip = "使用已有预览，只查 IMDb 单集目录，不重读三端历史。";
        tools.Children.Add(episodes);
        tools.Children.Add(ui.Button("连接与登录", (_, _) => openSettings()));
        bottom.Children.Add(edits);
        message = ui.Label("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        footer = ui.Label("", 13, muted: true);
        bottom.Children.Add(new ScrollViewer
        {
            Content = message, MaxHeight = 52, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        bottom.Children.Add(footer);

        table = CreateTable();
        var middle = new Grid();
        middle.Children.Add(table);
        empty = ui.Label("", 18);
        empty.TextAlignment = TextAlignment.Center;
        empty.IsHitTestVisible = false;
        emptyNote = ui.Label("", muted: true);
        emptyNote.TextAlignment = TextAlignment.Center;
        restore = ui.Button("恢复上次预览", (_, _) => sync.Restore(), true);
        connect = ui.Button("连接与登录", (_, _) => openSettings());
        reset = ui.Button("清除筛选", (_, _) => ResetFilters());
        emptyIcon = ui.Symbol("\uE895", 32);
        emptyIcon.HorizontalAlignment = HorizontalAlignment.Center;
        emptyIcon.Foreground = SystemParameters.HighContrast ? ui.Text : ui.AccentText;
        emptyIcon.Margin = new Thickness(0, 0, 0, 12);
        emptyActions = ui.Row();
        emptyActions.HorizontalAlignment = HorizontalAlignment.Center;
        emptyActions.Children.Add(connect);
        emptyActions.Children.Add(restore);
        emptyActions.Children.Add(reset);
        middle.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { emptyIcon, empty, emptyNote, emptyActions }
        });
        var frame = ui.Card(middle);
        frame.Margin = new Thickness(0);
        frame.Padding = new Thickness(6);
        layout.Children.Add(frame);
        table.SelectionChanged += (_, _) => SelectionChanged();
        table.MouseDoubleClick += (_, e) =>
        {
            if (match.IsEnabled && e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(table, source) is DataGridRow) MatchSelection();
        };
        search.TextChanged += (_, _) => Filter();
        type.SelectionChanged += (_, _) =>
        {
            kindFilter = type.SelectedIndex < 0 ? "all" : kinds[type.SelectedIndex].Item1;
            Filter();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && find.IsVisible)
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
            HorizontalGridLinesBrush = ui.Border, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0)
        };
        AutomationProperties.SetName(grid, "观看记录差异");
        AutomationProperties.SetHelpText(grid, "按住 Ctrl 或 Shift 多选，双击作品校对匹配。");
        if (!SystemParameters.HighContrast)
        {
            grid.Resources[SystemColors.HighlightBrushKey] = ui.Accent;
            grid.Resources[SystemColors.HighlightTextBrushKey] = ui.OnAccent;
            grid.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = ui.Tint;
            grid.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = ui.AccentText;
            var row = new Style(typeof(DataGridRow));
            var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(BackgroundProperty, ui.Canvas));
            row.Triggers.Add(hover);
            grid.RowStyle = row;
        }
        var style = new Style(typeof(DataGridColumnHeader));
        style.Setters.Add(new Setter(BackgroundProperty, ui.Surface));
        style.Setters.Add(new Setter(ForegroundProperty, ui.Muted));
        style.Setters.Add(new Setter(BorderBrushProperty, ui.Border));
        style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(0, 0, 0, 1)));
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(11, 0, 0, 0)));
        style.Setters.Add(new Setter(FontSizeProperty, 13d));
        style.Setters.Add(new Setter(FontWeightProperty, FontWeights.SemiBold));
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
            foreach (var (name, color) in new (string, Brush)[]
            {
                ("已排除", ui.Muted), ("已同步", ui.Success), ("待匹配", ui.Warning), ("需确认", ui.Warning),
                ("部分待同步", ui.Warning), ("待重试", ui.AccentText), ("待同步", ui.AccentText), ("同步失败", ui.Danger)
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
                MinWidth = size == 0 ? 180 : 80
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
        bool changedAccount = displayed is not null && displayed.Snapshot.Accounts != v?.Snapshot.Accounts;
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
        connect.Visibility = v is null && !sync.Busy ? Visibility.Visible : Visibility.Collapsed;
        filters.Visibility = find.Visibility = edits.Visibility = options.Visibility = apply.Visibility;
        bool firstScan = v is null && !recover && !sync.Busy;
        // On first use keep the scan beside sign-in. It joins the toolbar once a preview exists.
        if (firstScan && scan.Parent == toolbar)
        {
            toolbar.Children.Remove(scan);
            emptyActions.Children.Add(scan);
        }
        else if (!firstScan && scan.Parent == emptyActions)
        {
            emptyActions.Children.Remove(scan);
            toolbar.Children.Insert(toolbar.Children.IndexOf(pause), scan);
        }
        scan.Background = firstScan ? ui.Accent : ui.Surface;
        scan.BorderBrush = firstScan ? ui.Accent : ui.Border;
        scan.Foreground = firstScan ? ui.OnAccent : ui.Text;
        scan.FontWeight = firstScan ? FontWeights.SemiBold : FontWeights.Normal;
        options.IsEnabled = v is not null && !sync.Busy;
        episodes.IsEnabled = v is not null && !sync.Busy;
        retry.Visibility = v?.Journal.Approved.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        retry.IsEnabled = !sync.Busy && sync.Live && retry.Visibility == Visibility.Visible;
        progress.Visibility = sync.Busy ? Visibility.Visible : Visibility.Collapsed;
        progress.IsIndeterminate = sync.Busy && SystemParameters.ClientAreaAnimation;
        footer.Visibility = v is null ? Visibility.Collapsed : Visibility.Visible;
        footer.Text = v is null ? "" :
            $"上次扫描 {v.Snapshot.At.ToLocalTime():MM-dd HH:mm}    ·    " +
            (v.Journal.Paused && v.Journal.Options.Automatic ? "自动同步已暂停" : v.Journal.Options.Automatic
                ? $"自动同步每 {v.Journal.Options.Minutes} 分钟" : "自动同步已关闭") +
            (v.Journal.Options.Ratings ? "    ·    补齐未评星级" : "    ·    只同步已看") +
            (v.Journal.Options.Private ? "    ·    豆瓣新增仅自己可见" : "    ·    豆瓣新增可公开") +
            (!sync.Live ? "    ·    预览模式，可在「连接与登录」启用实际同步" : "");
        ShowProgress();
        // The saved observation did not change during login. Keep the current
        // selection, sort order, search and scroll position on the same profile.
        if (changedAccount) ResetFilters();
        else if (!resumed) Filter();
        else
        {
            apply.IsEnabled = sync.Live && !sync.Busy && visible.Any(row => row.Pending);
            SelectionChanged();
        }
    }

    private void ShowProgress()
    {
        message.Text = sync.Message;
        message.Foreground = sync.Error is null ? ui.Text : ui.Danger;
        message.Visibility = message.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        message.ToolTip = message.Text;
    }

    private void ResetFilters()
    {
        resetting = true;
        sourceFilter = filter = "all";
        type.SelectedIndex = 0;
        search.Clear();
        resetting = false;
        Filter();
    }

    private void Filter()
    {
        if (resetting) return;
        var term = search.Text.Trim();
        var view = sync.View;
        foreach (var (id, entry) in sources)
        {
            bool active = id == sourceFilter;
            entry.Button.IsEnabled = view is not null;
            entry.Button.BorderBrush = active ? ui.Accent : ui.Border;
            entry.Button.Background = active && !SystemParameters.HighContrast ? ui.Tint : ui.Surface;
            entry.Hint.Text = view is null ? "" : active ? "\uE73E" : "\uE71C";
            entry.Hint.Foreground = active && !SystemParameters.HighContrast ? ui.AccentText : ui.Muted;
            AutomationProperties.SetItemStatus(entry.Button, active ? "已筛选" : "");
        }
        var scoped = (view?.Rows ?? []).Where(row => WatchController.InScope(row, sourceFilter, kindFilter) &&
            (term.Length == 0 || SearchMatches(view!.Snapshot, row, term))).ToArray();
        tabs["review"].Button.Visibility = view?.Rows.Any(r => r.Review) == true ? Visibility.Visible : Visibility.Collapsed;
        tabs["deleted"].Button.Visibility = view?.Rows.Any(r => r.MatchDeleted) == true ? Visibility.Visible : Visibility.Collapsed;
        tabs["deferred"].Button.Visibility = view?.Rows.Any(r => r.Deferred && !r.Excluded) == true ? Visibility.Visible : Visibility.Collapsed;
        if (tabs[filter].Button.Visibility == Visibility.Collapsed) filter = "all";
        foreach (var (id, tab) in tabs)
        {
            tab.Button.Content = view is null ? tab.Title : $"{tab.Title} {scoped.Count(row => WatchController.Matches(row, id))}";
            bool active = filter == id;
            tab.Button.Background = active ? ui.Tint : Brushes.Transparent;
            tab.Button.BorderBrush = active ? ui.Accent : Brushes.Transparent;
            tab.Button.Foreground = active ? ui.AccentText : ui.Muted;
            tab.Button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            AutomationProperties.SetItemStatus(tab.Button, active ? "已选中" : "");
        }
        visible = scoped.Where(row => WatchController.Matches(row, filter)).ToArray();
        apply.IsEnabled = sync.Live && !sync.Busy && visible.Any(row => row.Pending);
        bool filtered = sourceFilter != "all" || kindFilter != "all" || filter != "all" || term.Length > 0;
        apply.Content = filtered ? "同步筛选结果" : "同步全部待处理";
        var lines = visible.Select(row => new WatchLine(row)).ToArray();
        table.ItemsSource = lines;
        table.Visibility = lines.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        reset.Visibility = lines.Length == 0 && filtered ? Visibility.Visible : Visibility.Collapsed;
        empty.Visibility = emptyIcon.Visibility = lines.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        emptyNote.Visibility = view is null && !sync.Busy ? Visibility.Visible : Visibility.Collapsed;
        emptyIcon.Text = filtered ? "\uE721" : "\uE895";
        empty.Text = view is not null ? filtered ? "没有符合条件的记录" : "暂无观看记录" :
            sync.Restoring ? "正在核对登录账号…" :
            sync.CanRestore ? "已找到上次预览" :
            sync.Busy ? "正在读取三个平台的观看记录…" :
            "预览三个平台的观看差异";
        emptyNote.Text = restore.Visibility == Visibility.Visible ? "核对登录账号后即可查看，无需重新扫描。" :
            "登录后即可扫描已看记录。确认前不会写入。";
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

    private void ToggleDeleted()
    {
        if (!deleteMatch.IsEnabled || sync.Busy || sync.View is not { } view) return;
        var rows = Selection();
        if (rows.Length == 0) return;
        bool delete = !rows.All(r => r.MatchDeleted);
        var name = rows.Length == 1 ? $"「{rows[0].Title}」" : $"选中的 {rows.Length} 条记录";
        if (delete && !ui.Confirm(this, "从待匹配列表删除？",
            $"{name}将移到「已删除」。其他平台的待同步操作会保留，各平台的观看记录和评分不受影响。",
            "删除", destructive: true)) return;
        sync.SetMatchDeleted(view, rows, delete);
    }

    private void SelectionChanged()
    {
        var rows = Selection();
        bool allowed = !sync.Busy && rows.Length != 0;
        var expanded = rows.Length == 0 ? rows : sync.View?.IncludeEpisodes(rows) ?? rows;
        var added = expanded.Length - rows.Length;
        exclude.Content = rows.Length > 0 && rows.All(r => r.Excluded) ? "恢复" : "排除";
        exclude.IsEnabled = allowed;
        bool restoreMatch = rows.Length > 0 && rows.All(r => r.MatchDeleted);
        bool canDelete = rows.Length > 0 && rows.All(r => WatchController.Matches(r, "match"));
        deleteMatch.Visibility = canDelete || restoreMatch || filter is "match" or "deleted" ? Visibility.Visible : Visibility.Collapsed;
        deleteMatch.IsEnabled = allowed && (restoreMatch || canDelete);
        deleteMatch.Content = restoreMatch || filter == "deleted" ? "恢复待匹配" : "删除待匹配";
        deleteMatch.Foreground = restoreMatch || filter == "deleted" ? ui.Text : ui.Danger;
        selected.IsEnabled = allowed && sync.Live && expanded.Any(row => row.Pending);
        match.IsEnabled = allowed && rows.Length == 1;
        detail.Visibility = visible.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        detail.Foreground = rows.Length == 0 ? ui.Muted : ui.Text;
        detail.Text = rows.Length switch
        {
            0 => "按住 Ctrl 或 Shift 多选，双击作品校对匹配。",
            1 => rows[0].Title + "    ·    " + (rows[0].Detail is { Length: > 0 } label ? label : rows[0].Reason),
            _ => $"选中 {rows.Length} 行，共 {expanded.Where(r => r.Pending).Sum(r => r.Tasks.Count)} 项待提交操作"
        };
        if (added > 0) detail.Text += $"    ·    同步选中时包含 {added} 条缺失单集";
        detail.ToolTip = detail.Text;
    }
}
