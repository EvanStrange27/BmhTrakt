using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace BmhTrakt;

internal sealed partial class WatchWindow
{
    private Window Dialog(string title, int width, Panel body)
    {
        var window = ui.Window("BmhTrakt · " + title, width, Math.Min(SystemParameters.WorkArea.Height, 760), body);
        if (IsLoaded) window.Owner = this;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        body.Children.Add(ui.Label(title, 23));
        return window;
    }

    private CheckBox Option(string label, bool enabled) => new()
    {
        Content = label, Foreground = ui.Text, IsChecked = enabled, Margin = new Thickness(0, 9, 0, 8)
    };

    private void Review(IEnumerable<WatchRow> rows, bool onlyQueue = false)
    {
        if (!sync.Live || sync.Busy || sync.View is not { } view) return;
        var operations = rows.Where(r => r.Pending).SelectMany(r => r.Tasks)
            .Where(t => !onlyQueue || view.Journal.Approved.Contains(t.Key)).ToArray();
        if (operations.Length == 0) return;
        ReviewDialog(view, operations).ShowDialog();
    }

    internal Window ReviewDialog(WatchView view, WatchOperation[] operations)
    {
        var body = ui.Body();
        var window = Dialog("确认跨平台同步", 710, body);
        body.Children.Add(ui.Label($"使用 {view.Snapshot.At.ToLocalTime():MM-dd HH:mm} 的本地预览，只访问勾选的目标平台。若来源有变化，请先重新扫描。", muted: true));
        body.Children.Add(ui.Label("核对目标账号后逐项检查，跳过已看标记，保留已有评分。写入后会回读确认。", 13, true));
        var switches = new Dictionary<RatingSite, CheckBox>();
        var reviewCount = operations.Count(t => t.ManualReview);
        var includeReview = Option($"包含 {reviewCount} 项按连续首播日推断的跨季对应", false);
        if (reviewCount > 0)
        {
            body.Children.Add(includeReview);
            body.Children.Add(ui.Label("两端分季、集数或集号不完全相同。请在「需确认」中核对 IMDb 季集号，确认后才勾选。", 13, true));
        }
        foreach (var group in operations.GroupBy(t => t.Site))
        {
            var toggle = Option(group.Key.Name(), true);
            body.Children.Add(toggle);
            switches.Add(group.Key, toggle);
        }
        var warnings = new StackPanel();
        body.Children.Add(warnings);
        var line = new FrameworkElementFactory(typeof(TextBlock));
        line.SetBinding(TextBlock.TextProperty, new Binding());
        line.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        var list = new ListBox
        {
            Height = 185, Background = ui.Surface, Foreground = ui.Text, BorderBrush = ui.Border,
            ItemTemplate = new DataTemplate { VisualTree = line }
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        body.Children.Add(list);
        var summary = ui.Label("");
        body.Children.Add(summary);
        var controls = ui.Row();
        var yes = ui.Button("确认写入", primary: true);
        var cancel = ui.Button("取消", (_, _) => window.Close());
        cancel.IsCancel = true;
        controls.Children.Add(yes);
        controls.Children.Add(cancel);
        body.Children.Add(controls);
        bool Included(WatchOperation t) => !t.ManualReview || includeReview.IsChecked == true;
        WatchOperation[] Picked() => operations.Where(task => Included(task) && switches[task.Site].IsChecked == true).ToArray();
        void Render()
        {
            foreach (var (site, toggle) in switches)
            {
                var available = operations.Where(t => t.Site == site && Included(t)).ToArray();
                toggle.Content = $"{site.Name()}　新增已看 {available.Count(t => t.AddWatch)} 项　" +
                    $"补齐评分 {available.Count(t => t.Rating.HasValue)} 项";
                toggle.IsEnabled = available.Length != 0;
            }
            var chosen = Picked();
            var sites = chosen.Select(t => t.Site).Distinct().ToArray();
            warnings.Children.Clear();
            void Warn(string line) => warnings.Children.Add(ui.Label(line, 13, muted: true));
            if (sites.Contains(RatingSite.Douban))
                Warn(view.Journal.Options.Private ? "豆瓣新建记录仅自己可见，已有条目保留原隐私设置。" :
                    "允许在豆瓣公开新增的观看记录。");
            if (chosen.Any(t => t.Site == RatingSite.Trakt && t.AddWatch))
                Warn("Trakt 可能将已看作品移出想看列表，已看单集会影响续播进度。");
            if (chosen.Any(t => t.Site == RatingSite.Trakt && t.AddWatch && t.At is null))
                Warn("没有标记日期的作品会按 Trakt 的未知日期处理。");
            var dated = chosen.Where(t => t.Site != RatingSite.Trakt && t.AddWatch).Select(t => t.Site.Name()).Distinct();
            if (string.Join("、", dated) is { Length: > 0 } names) Warn($"{names} 的观看日期以平台实际标记时间为准。");
            if (chosen.Any(t => t.Rating.HasValue)) Warn("评分会提交到选中的平台，按平台的可见范围展示。");
            list.ItemsSource = chosen.Select(t => $"{t.Media.Label}  ·  {t.Action}" +
                (t.AddWatch && t.Site == RatingSite.Trakt ? $"  ·  {t.At?.ToLocalTime().ToString("yyyy-MM-dd") ?? "日期未知"}" : "")).ToArray();
            summary.Text = chosen.Length == 0 ? "请选择要写入的目标平台。" :
                $"仅访问 {string.Join("、", sites.Select(s => s.Name()))}，提交 {chosen.Length} 项操作，可随时暂停。";
            yes.IsEnabled = chosen.Length != 0;
        }
        foreach (var checkbox in switches.Values) checkbox.Click += (_, _) => Render();
        includeReview.Click += (_, _) => Render();
        Render();
        yes.Click += (_, _) =>
        {
            if (sync.Busy || view != sync.View || !sync.Live) { window.Close(); return; }
            var keys = Picked().Select(t => t.Key).ToHashSet();
            window.Close();
            sync.Start(requested: keys, resolve: false);
        };
        return window;
    }

    private void Options()
    {
        if (sync.Busy || sync.View is not { } v) return;
        var body = ui.Body();
        var window = Dialog("同步设置", 590, body);
        var current = v.Journal.Options;
        var auto = Option("自动同步新增记录", current.Automatic && !v.Journal.Paused);
        var stars = Option("补齐其他平台上缺失的个人评分", current.Ratings);
        var privacy = Option("豆瓣新建观看记录仅自己可见", current.Private);
        body.Children.Add(auto);
        body.Children.Add(ui.Label("以最近一次扫描为起点，自动同步此后新增的观看记录。历史差异由你选择。已确认但未完成的任务会重试。", 13, true));
        body.Children.Add(ui.Label("检查间隔（分钟）"));
        var interval = ui.Input(current.Minutes.ToString());
        AutomationProperties.SetName(interval, "跨平台检查间隔");
        body.Children.Add(interval);
        body.Children.Add(ui.Label("每天全量复查一次。运行时需要在连接设置中启用实际同步。", 13, true));
        body.Children.Add(stars);
        body.Children.Add(ui.Label("将豆瓣星级乘二，换回豆瓣时折半向上取整。已有评分不覆盖，分值冲突不自动补分。", 13, true));
        body.Children.Add(privacy);
        body.Children.Add(ui.Label("保留已有条目的隐私、标签和短评。不联动删除或同步短评。IMDb 的评分、短评和签到也可能计入已看。", 13, true));
        var warning = ui.Label("");
        body.Children.Add(warning);
        var row = ui.Row();
        row.Children.Add(ui.Button("保存设置", (_, _) =>
        {
            if (sync.Busy || v != sync.View) { window.Close(); return; }
            if (!int.TryParse(interval.Text.Trim(), out var minutes) || minutes is < 1 or > 10080)
            { warning.Text = "请输入 1 至 10080 之间的整数。"; return; }
            var options = new WatchOptions(stars.IsChecked == true, privacy.IsChecked == true, auto.IsChecked == true, minutes);
            if (options.Automatic && (!current.Automatic || v.Journal.Paused ||
                current.Ratings != options.Ratings || current.Private != options.Private))
            {
                var since = current.Automatic && current.Ratings == options.Ratings ? "将继续自动同步新增记录。" :
                    $"最近一次扫描（{v.Snapshot.At.ToLocalTime():yyyy-MM-dd HH:mm}）后新增的已看记录将自动写到其他平台。";
                var note = since + (options.Ratings ? "同时会补齐缺失的个人评分。" : "") +
                    (options.Private ? "豆瓣新记录仅自己可见。" : "豆瓣新记录可公开。") +
                    "\nTrakt 已看单集会影响续播，相关作品可能移出想看列表。确定启用吗？";
                if (MessageBox.Show(window, note, "启用自动同步", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
            }
            sync.Configure(options);
            window.Close();
        }, true));
        row.Children.Add(ui.Button("取消", (_, _) => window.Close()));
        row.Children.Add(ui.Button("清除跨平台缓存", (_, _) =>
        {
            if (MessageBox.Show(window, "将移除当前账号组合的扫描结果、匹配、排除、队列和自动同步设置。各平台的记录及爆米花同步不受影响。确定清除吗？",
                "清除本地缓存", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            sync.Clear();
            window.Close();
        }));
        body.Children.Add(row);
        window.ShowDialog();
    }

    private void History()
    {
        var body = ui.Body();
        var window = Dialog("同步历史", 720, body);
        var events = sync.View?.Journal.Events ?? [];
        body.Children.Add(ui.Label("仅在本机保存本账号组合最近 500 次操作。", muted: true));
        body.Children.Add(new ListBox
        {
            Background = ui.Surface, Foreground = ui.Text, Height = 380, BorderBrush = ui.Border,
            ItemsSource = events.Select(log => $"{log.At:MM-dd HH:mm}    {(log.Failed ? "失败 · " : "")}{log.Title}    {log.Action}").ToArray()
        });
        body.Children.Add(ui.Button("关闭", (_, _) => window.Close()));
        window.ShowDialog();
    }

    private void MatchSelection()
    {
        if (!match.IsEnabled || sync.Busy || Selection() is not [var row] || sync.View is not { } view) return;
        var body = ui.Body();
        var dialog = Dialog("校对平台匹配", 645, body);
        body.Children.Add(ui.Label(row.Title, 17));
        var trakt = ui.Input();
        var imdb = ui.Input(row.ImdbId ?? "");
        var db = ui.Input(row.DoubanId ?? "");
        void Field(string label, TextBox input)
        {
            body.Children.Add(ui.Label(label, muted: true));
            AutomationProperties.SetName(input, label);
            body.Children.Add(input);
        }
        if (row.Media is null)
        {
            Field("Trakt 电影、季度或单集的官方链接", trakt);
            body.Children.Add(ui.Label("例如 https://trakt.tv/shows/friends/seasons/1", 13, true));
        }
        else body.Children.Add(ui.Label("Trakt　" + row.Media.Label + " · " + row.Key));
        Field("IMDb 编号或条目链接", imdb);
        if (row.Media?.Kind != Kind.Episode) Field("豆瓣电影或独立季度的编号、链接", db);
        imdb.IsReadOnly = row.Key.StartsWith("I:", StringComparison.Ordinal);
        db.IsReadOnly = row.Key.StartsWith("D:", StringComparison.Ordinal);
        body.Children.Add(ui.Label("仅保存编号对应关系，提交观看记录需要另行确认。剧集请逐季确认。", 13, true));
        var msg = ui.Label("");
        body.Children.Add(msg);
        var controls = ui.Row();
        var check = ui.Button("核对并保存", primary: true);
        var cancel = ui.Button("取消", (_, _) => dialog.Close());
        controls.Children.Add(check);
        controls.Children.Add(cancel);
        if (view.Catalog.Confirmed.ContainsKey(row.Key))
            controls.Children.Add(ui.Button("解除人工匹配", (_, _) =>
            {
                if (!sync.Busy && view == sync.View) sync.Forget(row);
                dialog.Close();
            }));
        body.Children.Add(controls);
        check.Click += async (_, _) =>
        {
            try
            {
                check.IsEnabled = false;
                msg.Text = "正在核对条目…";
                var mapping = await sync.ValidateAsync(row, new(trakt.Text, imdb.Text, db.Text));
                if (!dialog.IsVisible) return;
                if (MessageBox.Show(dialog, mapping.Summary + "\n\n确认对应关系吗？", "核对作品", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                {
                    sync.Confirm(view, mapping);
                    dialog.Close();
                }
                else msg.Text = "未保存，可修改后再试。";
            }
            catch (Exception error) { msg.Text = WatchEngine.ErrorText(error); }
            finally { check.IsEnabled = true; }
        };
        dialog.Closed += (_, _) => { if (!check.IsEnabled) sync.Cancel(); };
        dialog.ShowDialog();
    }
}
