using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace BmhTrakt;

internal sealed partial class WatchWindow
{
    private Window Dialog(string title, int width, Panel body, Button action, FrameworkElement? leading = null, bool cancel = true)
    {
        // Keep the decision and its consequences in view even on a small display.
        var shell = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(26, 8, 26, 15) };
        var buttons = ui.Row();
        if (cancel)
        {
            var back = ui.Button("取消");
            back.IsCancel = true;
            back.MinWidth = 76;
            buttons.Children.Add(back);
        }
        action.MinWidth = 86;
        action.Margin = new Thickness(0, 3, 0, 3);
        buttons.Children.Add(action);
        DockPanel.SetDock(buttons, Dock.Right);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        bar.Children.Add(buttons);
        if (leading is not null)
        {
            leading.HorizontalAlignment = HorizontalAlignment.Left;
            leading.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(leading);
        }
        DockPanel.SetDock(bar, Dock.Bottom);
        shell.Children.Add(bar);
        body.Margin = new Thickness(26, 20, 26, 4);
        body.Children.Add(ui.Label(title, 23));
        shell.Children.Add(Ui.Scroll(body));
        var window = ui.Window("爆米花同步 · " + title, width, 760, shell, scrollable: false);
        window.SizeToContent = SizeToContent.Height;
        window.MinHeight = 0;
        window.MaxHeight = Math.Min(SystemParameters.WorkArea.Height, 760);
        window.ShowInTaskbar = false;
        if (IsLoaded) window.Owner = this;
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        return window;
    }

    private CheckBox Option(string label, bool enabled) => new()
    {
        Content = label, Foreground = ui.Text, IsChecked = enabled, Margin = new Thickness(0, 2, 0, 2)
    };

    private ListBox DetailsList(string name, int height)
    {
        var line = new FrameworkElementFactory(typeof(TextBlock));
        line.SetBinding(TextBlock.TextProperty, new Binding());
        line.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        var list = new ListBox
        {
            Height = height, BorderThickness = new Thickness(0), ItemTemplate = new DataTemplate { VisualTree = line }
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, name);
        return list;
    }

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
        var yes = ui.Button("确认写入", primary: true);
        var summary = ui.Label("");
        summary.Margin = new Thickness(0, 0, 14, 0);
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        var window = Dialog("确认跨平台同步", 710, body, yes, summary);
        body.Children.Add(ui.Label($"使用 {view.Snapshot.At.ToLocalTime():MM-dd HH:mm} 的本地预览。若来源有变化，请先重新扫描。", muted: true));
        var switches = new Dictionary<RatingSite, (CheckBox Toggle, TextBlock Count)>();
        var reviewCount = operations.Count(t => t.ManualReview);
        var includeReview = Option($"包含 {reviewCount} 项需核对的季度或单集匹配", false);
        if (reviewCount > 0)
        {
            includeReview.Foreground = ui.Warning;
            body.Children.Add(includeReview);
            var hint = ui.Label("勾选前，请先在「需确认」中核对匹配依据和目标季集号。", 13, true);
            hint.Margin = new Thickness(27, 0, 0, 4);
            body.Children.Add(hint);
        }
        var destinations = new StackPanel();
        foreach (var group in operations.GroupBy(t => t.Site))
        {
            var toggle = Option(group.Key.Name(), true);
            var count = ui.Label("", muted: true);
            count.Margin = new Thickness(98, 0, 0, 0);
            count.VerticalAlignment = VerticalAlignment.Center;
            count.IsHitTestVisible = false;
            destinations.Children.Add(new Grid { Children = { toggle, count } });
            switches.Add(group.Key, (toggle, count));
        }
        var card = ui.Card(destinations);
        card.Padding = new Thickness(15, 7, 15, 7);
        body.Children.Add(card);
        body.Children.Add(ui.Label("核对账号后逐项写入并回读确认。跳过已看标记，保留已有评分。", 13, true));
        var warnings = new StackPanel();
        body.Children.Add(warnings);
        var list = DetailsList("待写入的操作", 168);
        var details = ui.Card(list);
        details.Padding = new Thickness(5);
        details.Margin = new Thickness(0, 8, 0, 0);
        body.Children.Add(details);
        bool Included(WatchOperation t) => !t.ManualReview || includeReview.IsChecked == true;
        WatchOperation[] Picked() => operations.Where(task => Included(task) && switches[task.Site].Toggle.IsChecked == true).ToArray();
        void Render()
        {
            foreach (var (site, (toggle, count)) in switches)
            {
                var available = operations.Where(t => t.Site == site && Included(t)).ToArray();
                count.Text = $"新增已看 {available.Count(t => t.AddWatch)} 项　" +
                    $"补齐评分 {available.Count(t => t.Rating.HasValue)} 项";
                AutomationProperties.SetHelpText(toggle, count.Text);
                toggle.IsEnabled = available.Length != 0;
            }
            var chosen = Picked();
            var sites = chosen.Select(t => t.Site).Distinct().ToArray();
            warnings.Children.Clear();
            void Warn(string line, bool important = false)
            {
                var notice = ui.Label(line, 13, muted: true);
                notice.Margin = new Thickness(0, 0, 0, 4);
                if (important) notice.Foreground = ui.Warning;
                warnings.Children.Add(notice);
            }
            if (sites.Contains(RatingSite.Douban))
                Warn(view.Journal.Options.Private ? "豆瓣新建记录仅自己可见，已有条目保留原隐私设置。" :
                    "豆瓣新增的观看记录可公开。", !view.Journal.Options.Private);
            if (chosen.Any(t => t.Site == RatingSite.Trakt && t.AddWatch))
                Warn("Trakt 可能将已看作品移出想看列表，已看单集会影响续播进度。");
            if (chosen.Any(t => t.Site == RatingSite.Trakt && t.AddWatch && t.At is null))
                Warn("没有标记日期的作品会按 Trakt 的未知日期处理。");
            var dated = chosen.Where(t => t.Site != RatingSite.Trakt && t.AddWatch).Select(t => t.Site.Name()).Distinct();
            if (string.Join("、", dated) is { Length: > 0 } names) Warn($"{names} 的观看日期以平台实际标记时间为准。");
            if (chosen.Any(t => t.Rating.HasValue)) Warn("评分会提交到选中的平台，按平台的可见范围展示。");
            list.ItemsSource = chosen.Select(t => $"{t.Media.Label}  ·  {t.Action}" +
                (t.AddWatch && t.Site == RatingSite.Trakt ? $"  ·  {t.At?.ToLocalTime().ToString("yyyy-MM-dd") ?? "日期未知"}" : "")).ToArray();
            details.Visibility = chosen.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            summary.Text = chosen.Length == 0 ? "请选择要写入的目标平台。" :
                $"仅访问 {string.Join("、", sites.Select(s => s.Name()))}，提交 {chosen.Length} 项操作，可随时暂停。";
            yes.IsEnabled = chosen.Length != 0;
        }
        foreach (var (checkbox, _) in switches.Values) checkbox.Click += (_, _) => Render();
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
        OptionsDialog(v).ShowDialog();
    }

    internal Window OptionsDialog(WatchView v)
    {
        var body = ui.Body();
        var save = ui.Button("保存设置", primary: true);
        var clear = ui.Button("清除跨平台缓存");
        clear.Foreground = ui.Danger;
        var window = Dialog("同步设置", 590, body, save, clear);
        var current = v.Journal.Options;
        var auto = Option("自动同步新增记录", current.Automatic && !v.Journal.Paused);
        var stars = Option("补齐其他平台上缺失的个人评分", current.Ratings);
        var privacy = Option("豆瓣新建观看记录仅自己可见", current.Private);
        var schedule = new StackPanel();
        schedule.Children.Add(auto);
        schedule.Children.Add(ui.Label("同步最近一次扫描后新增的观看记录，并重试已确认的未完成任务。历史差异由你选择。", 13, true));
        var frequency = ui.Row();
        frequency.VerticalAlignment = VerticalAlignment.Center;
        var caption = ui.Label("检查间隔");
        caption.VerticalAlignment = VerticalAlignment.Center;
        frequency.Children.Add(caption);
        var interval = ui.Input(current.Minutes.ToString());
        interval.Width = 88;
        interval.Margin = new Thickness(12, 0, 8, 0);
        AutomationProperties.SetName(interval, "跨平台检查间隔（分钟）");
        AutomationProperties.SetHelpText(interval, "输入 1 至 10080 之间的整数");
        frequency.Children.Add(interval);
        var unit = ui.Label("分钟", muted: true);
        unit.VerticalAlignment = VerticalAlignment.Center;
        frequency.Children.Add(unit);
        schedule.Children.Add(frequency);
        var warning = ui.Label("请输入 1 至 10080 之间的整数。", 13);
        warning.Foreground = ui.Danger;
        AutomationProperties.SetLiveSetting(warning, AutomationLiveSetting.Polite);
        schedule.Children.Add(warning);
        schedule.Children.Add(ui.Label("每天全量复查一次。请先在「连接与登录」中启用实际同步。", 13, true));
        body.Children.Add(ui.Card(schedule));
        var rules = new StackPanel();
        rules.Children.Add(stars);
        rules.Children.Add(ui.Label("豆瓣星级乘二，换回豆瓣时折半向上取整。保留已有评分，分值冲突时不自动补分。", 13, true));
        rules.Children.Add(new Border { Height = 1, Background = ui.Border, Margin = new Thickness(0, 8, 0, 8) });
        rules.Children.Add(privacy);
        rules.Children.Add(ui.Label("保留已有条目的隐私、标签和短评。不联动删除或同步短评。", 13, true));
        body.Children.Add(ui.Card(rules));
        body.Children.Add(ui.Label("IMDb 的评分、短评和签到也可能计入已看。", 13, true));
        bool ValidateInterval(out int minutes)
        {
            bool valid = int.TryParse(interval.Text.Trim(), out minutes) && minutes is >= 1 and <= 10080;
            save.IsEnabled = valid;
            warning.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
            interval.BorderBrush = valid ? ui.Outline : ui.Danger;
            return valid;
        }
        interval.TextChanged += (_, _) => ValidateInterval(out _);
        ValidateInterval(out _);
        save.Click += (_, _) =>
        {
            if (sync.Busy || v != sync.View) { window.Close(); return; }
            if (!ValidateInterval(out var minutes)) return;
            var options = new WatchOptions(stars.IsChecked == true, privacy.IsChecked == true, auto.IsChecked == true, minutes);
            if (options.Automatic && (!current.Automatic || v.Journal.Paused ||
                current.Ratings != options.Ratings || current.Private != options.Private))
            {
                var since = current.Automatic && current.Ratings == options.Ratings ? "将继续自动同步新增记录。" :
                    $"最近一次扫描（{v.Snapshot.At.ToLocalTime():yyyy-MM-dd HH:mm}）后新增的已看记录将自动写到其他平台。";
                var note = since + (options.Ratings ? "同时会补齐缺失的个人评分。" : "") +
                    (options.Private ? "豆瓣新记录仅自己可见。" : "豆瓣新记录可公开。") +
                    "\nTrakt 已看单集会影响续播，相关作品可能移出想看列表。";
                if (!ui.Confirm(window, "启用自动同步？", note, "启用自动同步")) return;
            }
            if (!sync.Busy && v == sync.View) sync.Configure(options);
            window.Close();
        };
        clear.Click += (_, _) =>
        {
            if (!ui.Confirm(window, "清除跨平台缓存？",
                "将移除当前账号组合的扫描结果、匹配、排除、队列和自动同步设置。各平台的记录及爆米花同步不受影响。",
                "清除缓存", destructive: true)) return;
            if (!sync.Busy && v == sync.View) sync.Clear();
            window.Close();
        };
        return window;
    }

    private void History() => HistoryDialog().ShowDialog();

    internal Window HistoryDialog()
    {
        var body = ui.Body();
        var close = ui.Button("关闭");
        close.IsCancel = true;
        var window = Dialog("同步历史", 720, body, close, cancel: false);
        var events = sync.View?.Journal.Events ?? [];
        if (events.Count == 0)
        {
            var empty = ui.Label(sync.View is null ? "请先恢复预览或扫描记录，再查看当前账号的同步历史。" :
                "当前账号组合还没有同步记录。", muted: true);
            empty.TextAlignment = TextAlignment.Center;
            empty.Margin = new Thickness(0, 30, 0, 30);
            body.Children.Add(ui.Card(empty));
        }
        else
        {
            body.Children.Add(ui.Label("仅在本机保存当前账号组合最近 500 次操作。", muted: true));
            var list = DetailsList("同步历史", 380);
            list.ItemsSource = events.Select(log => $"{log.At:MM-dd HH:mm}    {(log.Failed ? "失败 · " : "")}{log.Title}    {log.Action}").ToArray();
            var card = ui.Card(list);
            card.Padding = new Thickness(5);
            body.Children.Add(card);
        }
        return window;
    }

    private void MatchSelection()
    {
        if (!match.IsEnabled || sync.Busy || Selection() is not [var row] || sync.View is not { } view) return;
        MatchDialog(view, row).ShowDialog();
    }

    internal Window MatchDialog(WatchView view, WatchRow row)
    {
        var body = ui.Body();
        var check = ui.Button("核对并保存", primary: true);
        var forget = ui.Button("解除人工匹配");
        forget.Foreground = ui.Danger;
        forget.Visibility = view.Catalog.Confirmed.ContainsKey(row.Key) ? Visibility.Visible : Visibility.Collapsed;
        var dialog = Dialog("校对平台匹配", 645, body, check, forget);
        body.Children.Add(ui.Label(row.Title, 17));
        var fields = new StackPanel();
        var trakt = ui.Input();
        var imdb = ui.Input(row.ImdbId ?? "");
        var db = ui.Input(row.DoubanId ?? "");
        imdb.IsReadOnly = !WatchSuggestions.CanEdit(view, row, RatingSite.Imdb);
        db.IsReadOnly = row.Key.StartsWith("D:", StringComparison.Ordinal);
        var msg = ui.Label("");
        AutomationProperties.SetLiveSetting(msg, AutomationLiveSetting.Polite);
        if (row.Media?.Kind is null or Kind.Season && !row.Excluded && !row.MatchDeleted)
        {
            // Only the existing, independently verified plan can use the
            // one-step confirmation path. Keep all manual suggestions separate.
            foreach (var proposal in WatchCandidates.Build(view).Where(c => c.Key == row.Key ||
                db.IsReadOnly && c.Link.Douban == row.DoubanId || imdb.IsReadOnly && c.Link.WholeSeries == row.ImdbId))
            {
                var review = ui.Button("核对候选", (_, _) =>
                {
                    if (!ui.Confirm(dialog, "确认季度匹配？", proposal.Link.Media.Label + "\n" + proposal.Evidence +
                        "\n\n仅保存本地匹配，写入平台需另行确认。", "保存匹配")) return;
                    try { sync.ConfirmCandidates(view, [proposal]); dialog.Close(); }
                    catch (WatchFailure error) { msg.Foreground = ui.Danger; msg.Text = error.Message; }
                });
                fields.Children.Add(TrayApp.FieldRow(ui.Label(proposal.Link.Media.Label + " · " + proposal.Evidence, 13), review));
            }
        }
        ContentControl? expanded = null;
        Button? current = null;
        void Field(RatingSite site, string label, TextBox? input)
        {
            var service = site.Name();
            var heading = new DockPanel { Margin = new Thickness(0, 4, 0, 2) };
            var icon = ui.ServiceIcon(service, 20);
            icon.Margin = new Thickness(0, 0, 8, 0);
            heading.Children.Add(icon);
            var caption = service + "  " + label + (input?.IsReadOnly == true ? "（只读）" : "");
            heading.Children.Add(ui.Label(caption));
            fields.Children.Add(heading);
            if (input is null) return;
            AutomationProperties.SetName(input, caption);
            if (input.IsReadOnly)
            {
                input.Background = ui.Canvas;
                fields.Children.Add(input);
                return;
            }
            var candidates = new ContentControl();
            var toggle = ui.Button("候选");
            AutomationProperties.SetName(toggle, service + " 匹配候选");
            fields.Children.Add(TrayApp.FieldRow(input, toggle));
            fields.Children.Add(candidates);
            void Toggle()
            {
                if (expanded is not null) expanded.Content = null;
                if (current is not null) current.Content = "候选";
                if (expanded == candidates) { expanded = null; current = null; return; }
                var options = WatchSuggestions.For(view, row, site);
                expanded = candidates;
                current = toggle;
                toggle.Content = "收起";
                candidates.Content = new MatchPicker(ui, site, input, options.Query,
                    (query, token) => sync.SearchAsync(view, options, query, token),
                    (choice, token) => sync.SearchAsync(view, options, choice.Title, token, choice.ShowId), options.Local);
            }
            toggle.Click += (_, _) => Toggle();
            if (expanded is null && input.Text.Length == 0) Toggle();
        }
        if (row.Media is null)
        {
            Field(RatingSite.Trakt, "电影、季度或单集的官方链接", trakt);
        }
        else Field(RatingSite.Trakt, row.Key, null);
        Field(RatingSite.Imdb, "编号或条目链接", imdb);
        if (db.IsReadOnly || WatchSuggestions.CanEdit(view, row, RatingSite.Douban))
            Field(RatingSite.Douban, "电影或独立季度的编号、链接", db);
        body.Children.Add(ui.Card(fields));
        body.Children.Add(ui.Label("仅保存编号对应关系，提交观看记录需要另行确认。剧集请逐季确认。", 13, true));
        body.Children.Add(msg);
        forget.Click += (_, _) =>
        {
            if (!sync.Busy && view == sync.View) sync.Forget(row);
            dialog.Close();
        };
        bool validating = false;
        check.Click += async (_, _) =>
        {
            try
            {
                if (sync.Busy || view != sync.View) throw new WatchFailure("预览已变化或正在刷新，请重新匹配。");
                check.IsEnabled = forget.IsEnabled = fields.IsEnabled = false;
                validating = true;
                msg.Foreground = ui.Muted;
                msg.Text = "正在核对条目…";
                var mapping = await sync.ValidateAsync(row, new(trakt.Text, imdb.Text, db.Text));
                validating = false;
                if (!dialog.IsVisible) return;
                if (ui.Confirm(dialog, "确认作品对应关系？", mapping.Summary, "保存匹配"))
                {
                    sync.Confirm(view, mapping);
                    dialog.Close();
                }
                else msg.Text = "未保存，可修改后再试。";
            }
            catch (Exception error)
            {
                msg.Foreground = ui.Danger;
                msg.Text = WatchEngine.ErrorText(error);
                msg.BringIntoView();
            }
            finally { validating = false; check.IsEnabled = forget.IsEnabled = fields.IsEnabled = true; }
        };
        dialog.Closed += (_, _) => { if (validating) sync.Cancel(); };
        return dialog;
    }
}
