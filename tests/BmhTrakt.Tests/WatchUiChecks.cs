using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BmhTrakt;

internal static class WatchUiChecks
{
    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T item) yield return item;
        for (int n = 0; n < VisualTreeHelper.GetChildrenCount(root); n++)
            foreach (var nested in Find<T>(VisualTreeHelper.GetChild(root, n))) yield return nested;
    }

    internal static void CheckWindow(Action<bool, string> check, string? folder = null)
    {
        var dir = Directory.CreateTempSubdirectory("watch-ui-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            var trakt = new TraktClient(store, new HttpClient());
            var runner = new SyncRunner(store, new RecentReader(() => null), trakt) { Live = true };
            var gate = new SemaphoreSlim(1, 1);
            var session = new WatchChecks.Session { StopReading = true };
            WatchController Create() => new(store, runner, trakt, _ => gate, default, _ => session);
            store.SetAccount(WatchChecks.Accounts.Trakt);
            var empty = new WatchWindow(Create(), () => { });
            Render(empty, 1000, 680, folder, "empty");
            check(Find<Button>((DependencyObject)empty.Content).Any(button =>
                Equals(button.Content, "扫描全部记录") && button.IsEnabled), "first launch offers a read-only scan");
            empty.Close();

            var storage = new WatchStorage(store);
            var snapshot = WatchChecks.Empty();
            var movie = WatchChecks.Movie;
            snapshot.Douban["1889243"] = new("1889243", "星际穿越 / Interstellar", "entry", true, WatchChecks.Now, 5);
            snapshot.Imdb["tt0111161"] = new("tt0111161", "肖申克的救赎", "movie", true, WatchChecks.Now.AddDays(-2), 9);
            var catalog = WatchChecks.Movies();
            catalog.Titles["Movie:90"] = new(Kind.Movie, 90, "肖申克的救赎", 1994, Imdb: "tt0111161");
            snapshot.Imdb["tt0108778"] = new("tt0108778", "老友记", "series", true, WatchChecks.Now.AddDays(-1));
            var firstSeason = new Media(Kind.Season, 7001, "Friends", 1994, 90, 1);
            catalog.Shows[90] = new(90, firstSeason.Title, "tt0108778", true,
                [new(firstSeason, [], 24), new(firstSeason with { Id = 7002, Season = 2 }, [], 24)], WatchChecks.Now);
            for (int n = 0; n < 1200; n++)
            {
                var ep = new Media(Kind.Episode, 300 + n, "示例剧集", 2020, 51, 1 + n / 20, n % 20 + 1, $"tt{320000 + n}");
                snapshot.Trakt[ep.Key] = new(ep, WatchChecks.Now.AddDays(-n - 3));
                snapshot.Imdb[ep.Imdb!] = new(ep.Imdb!, ep.Title, "episode", true, WatchChecks.Now.AddDays(-n - 3), 8);
            }
            var season = new Media(Kind.Season, 6001, "分季示例", 2020, 97, 2);
            var missing = Enumerable.Range(1, 3).Select(n =>
                new Media(Kind.Episode, 6050+n, season.Title, 2020, 97, 2, n, Aired: WatchChecks.Now.AddDays(-70+n*7))).ToArray();
            foreach (var episode in missing) snapshot.Trakt[episode.Key] = new(episode, WatchChecks.Now.AddDays(-3), "tt9000000");
            catalog.Shows[97] = new(97, season.Title, "tt9000000", true, [new(season, missing, 3)], WatchChecks.Now);
            catalog.EpisodeIds["tt9000000"] = new(WatchChecks.Now, missing.Select(e => new ExternalEpisode(
                $"tt700{e.Id}", 1, e.Episode+24, DateOnly.FromDateTime(e.Aired!.Value.UtcDateTime))).ToArray());
            storage.Save(snapshot);
            storage.Save(snapshot.Accounts, catalog);
            storage.Activate(snapshot.Accounts);
            var controller = Create();
            var window = new WatchWindow(controller, () => { });
            Render(window, 1040, 720, folder, "review");
            var content = (DependencyObject)window.Content;
            var table = Find<DataGrid>(content).Single();
            check(table.Items.Count == 1207 && Find<DataGridRow>(table).Count() < 50, "virtualize preview rows");
            var settings = window.OptionsDialog(controller.View!);
            Render(settings, 540, 550, folder, "options");
            var options = (DependencyObject)settings.Content;
            var interval = Find<TextBox>(options).Single();
            var save = Find<Button>(options).Single(button => Equals(button.Content, "保存设置"));
            interval.Text = "0";
            check(!save.IsEnabled && Find<Button>(options).Any(button => button.IsCancel),
                "an invalid interval disables saving without trapping the user");
            interval.Text = "120";
            check(save.IsEnabled, "correcting the interval enables saving");
            settings.Close();
            var history = window.HistoryDialog();
            Render(history, 640, 305, folder, "history");
            check(Find<TextBlock>((DependencyObject)history.Content).Any(label => label.Text.Contains("还没有同步记录")),
                "empty history explains the current account scope");
            history.Close();
            var mapping = window.MatchDialog(controller.View!, controller.View!.Rows.First(row => row.Media is null));
            Render(mapping, 620, 660, folder, "match");
            check(Find<TextBox>((DependencyObject)mapping.Content).All(input =>
                System.Windows.Automation.AutomationProperties.GetName(input).Length > 0),
                "every match field includes its platform in the accessible name");
            var choices = Find<ListBox>((DependencyObject)mapping.Content).Single();
            choices.SelectedIndex = 1;
            check(choices.Items.Count == 2 && Find<TextBox>((DependencyObject)mapping.Content)
                .Any(t => t.Text == "https://trakt.tv/shows/90/seasons/2") && controller.View!.Catalog.Confirmed.Count == 0 &&
                session.Writes.Count == 0, "choosing a local series candidate fills an explicit season without committing");
            Render(mapping, 560, 540, folder, "match-selected");
            mapping.Close();
            var beforeDelete = controller.View!;
            var unresolved = beforeDelete.Rows.Single(r => r.Key == "I:tt0108778");
            var matchFilter = Find<Button>(content).Single(b => Equals(b.Content, "待匹配 2"));
            matchFilter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            table.SelectedIndex = 0;
            Render(window, 822, 525, folder, "match-filter");
            check(Find<Button>(content).Single(b => Equals(b.Content, "删除待匹配")).IsEnabled &&
                controller.SetMatchDeleted(beforeDelete, [unresolved], true) && table.Items.Count == 1 &&
                storage.Load()!.Rows.Single(r => r.Key == unresolved.Key) is { MatchDeleted: true, Done: false, Excluded: false } &&
                !controller.SetMatchDeleted(beforeDelete, [unresolved], true),
                "delete removes only the selected unresolved row, persists and rejects stale views");
            Find<Button>(content).Single(b => Equals(b.Content, "已删除 1")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            table.SelectedIndex = 0;
            Find<Button>(content).Single(b => Equals(b.Content, "恢复待匹配")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(table.Items.Count == 1207 && storage.Load()!.Rows.Single(r => r.Key == unresolved.Key).NeedsMatch &&
                session.HistoryReads == 0 && session.Writes.Count == 0, "restore brings back unresolved rows without platform activity");
            var review = window.ReviewDialog(controller.View!,controller.View!.Rows.SelectMany(row => row.Tasks).ToArray());
            Render(review, 690, 710, folder, "confirm");
            var confirm = (DependencyObject)review.Content;
            var summaries = Find<ListBox>(confirm).Single();
            var toggle = Find<CheckBox>(confirm).Single(c => c.Content.ToString()!.StartsWith("包含 "));
            check(toggle.IsChecked == false && summaries.Items.Count==4, "bulk review defaults to direct mappings only");
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(summaries.Items.Count==7, "separate opt-in includes the three cross-season episode actions");
            foreach (var site in Find<CheckBox>(confirm).Where(c => c != toggle && !c.Content.ToString()!.StartsWith("IMDb")).ToArray())
            {
                site.IsChecked = false;
                site.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Render(review, 690, 600, folder, "imdb");
            check(Find<TextBlock>(confirm).Any(t => t.Text.Contains("本地预览")) &&
                Find<TextBlock>(confirm).Any(t => t.Text.StartsWith("仅访问 IMDb，")) &&
                Find<TextBlock>(confirm).All(t => !t.Text.Contains("豆瓣新建")) &&
                summaries.Items.Cast<string>().All(line => line.Contains("IMDb")),
                "manual confirmation distinguishes the local preview from the selected online destination");
            review.Close();
            var dbFilter = Find<Button>(content).Single(button =>
                System.Windows.Automation.AutomationProperties.GetName(button) == "筛选豆瓣已看");
            dbFilter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(table.Items.Count == 1 && ((WatchLine)table.Items[0]).Row.Douban &&
                Find<Button>(content).Any(b => Equals(b.Content, "同步筛选结果") && b.IsEnabled),
                "source filter limits preview and bulk action to the selected library");
            table.SelectedIndex = 0;
            var selected = table.SelectedItem;
            WaitOnUi(() => controller.SignInAsync(RatingSite.Douban, () =>
            {
                check(Find<DockPanel>(content).First().Visibility == Visibility.Hidden && controller.View is null,
                    "login hides the prior preview while credentials may be changing");
                return Task.CompletedTask;
            }));
            check(ReferenceEquals(selected, table.SelectedItem) && table.Items.Count == 1 &&
                Find<DockPanel>(content).First().Visibility == Visibility.Visible,
                "same-account login preserves the selected row and source filter");
            dbFilter.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(table.Items.Count == 1207, "the same source button clears its filter");
            table.SelectedIndex = 0;
            var exclude = Find<Button>(content).Single(button => Equals(button.Content, "排除"));
            exclude.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(controller.View!.Rows.Count(row => row.Excluded) == 1, "exclude a preview row locally");
            Find<TextBox>(content).Single().Text = "Interstellar";
            check(table.Items.Count == 1 && ((WatchLine)table.Items[0]).Row.Key == movie.Key,
                "search by an alternate title from another service");
            Find<TextBox>(content).Single().Text = "tt0111161";
            check(table.Items.Count == 1 && ((WatchLine)table.Items[0]).Row.Key == "Movie:90", "filter by IMDb ID");
            var type = Find<ComboBox>(content).Single();
            type.SelectedIndex = 2;
            Render(window, 822, 525, folder, "filtered");
            var reset = Find<Button>(content).Single(button => Equals(button.Content, "清除筛选"));
            check(table.Items.Count == 0 && reset.Visibility == Visibility.Visible, "offer a way out of an empty search");
            reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(table.Items.Count == 1207 && type.SelectedIndex == 0 && Find<TextBox>(content).Single().Text == "",
                "reset search together with type and status filters");
            window.Close();
            var small = new WatchWindow(controller, () => { });
            Render(small, 822, 525, folder, "small");
            var root = (DependencyObject)small.Content;
            var manual = Find<Button>(root).Single(button => Equals(button.Content, "需确认 3"));
            manual.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(Find<DataGrid>(root).Single().Items.Count==3, "the review tab isolates inferred episode links");
            session.IdentityError = new WatchFailure("豆瓣 · 访问受限，请稍后再试或完成登录验证。");
            WaitOnUi(() => controller.SignInAsync(RatingSite.Douban, () => Task.CompletedTask));
            Render(small, 822, 525, folder, "restore");
            var restore = Find<Button>(root).Single(b => Equals(b.Content, "恢复上次预览"));
            check(restore.Visibility == Visibility.Visible && Find<DataGrid>(root).Single().Items.Count == 0 &&
                Find<TextBlock>(root).Count(text => text.Text == "待核验") == 3 &&
                Find<Button>(root).Any(b => Equals(b.Content, "同步选中") && !b.IsEnabled),
                "verification failure offers a safe retry and never exposes unverified items");
            session.IdentityError = null;
            WaitOnUi(() =>
            {
                restore.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return controller.WaitAsync();
            });
            check(restore.Visibility == Visibility.Collapsed && Find<DataGrid>(root).Single().Items.Count == 1207 &&
                controller.View!.Snapshot.At == snapshot.At && session.HistoryReads == 0 && session.Writes.Count == 0,
                "the restore button recovers a saved preview without reading or writing history");
            Render(small, 822, 525, folder, "restored");
            small.Close();

            // A legacy queue stored thousands of skipped writes as errors after a platform paused.
            foreach (var play in snapshot.Trakt.Values)
                if (play.Media.Imdb is string id) snapshot.Imdb.Remove(id);
            var journal = new WatchJournal { CatalogWarning = "豆瓣 · 上次扫描受限" };
            var planned = WatchPlanner.Build(snapshot, catalog, journal);
            foreach (var task in planned.Rows.SelectMany(row => row.Tasks).Where(t => !t.ManualReview))
            {
                journal.Approved.Add(task.Key);
                journal.Errors[task.Key] = task.Site.Name() + " 已暂停访问，保留任务稍后重试。";
            }
            var mixed = planned.Rows.Single(row => row.Key == movie.Key).Tasks;
            journal.Errors[mixed.Last().Key] = "尚未回读到目标记录。";
            storage.Save(snapshot);
            storage.Save(snapshot.Accounts, journal);
            var resumed = new WatchWindow(Create(), () => { });
            Render(resumed, 822, 525, folder, "retry");
            var queue = (DependencyObject)resumed.Content;
            var grid = Find<DataGrid>(queue).Single();
            var failed = Find<Button>(queue).Single(b => Equals(b.Content, "失败 1"));
            var deferred = Find<Button>(queue).Single(b => Equals(b.Content, "待重试 1201"));
            check(Find<Button>(queue).Any(b => Equals(b.Content, "继续未完成") && b.IsEnabled) &&
                Find<TextBox>(queue).Single().ActualWidth >= 125 &&
                Find<TextBlock>(queue).All(t => !t.Text.Contains("上次扫描受限")),
                "a large paused queue leaves room for search and does not present a stale catalog warning");
            failed.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(grid.Items.Count == 1 && grid.Items[0] is WatchLine { State: "同步失败", Row.Failed: true } line &&
                line.Row.Key == movie.Key, "a deferred target never masks another target's failure");
            deferred.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(grid.Items.Count == 1201 && grid.Items.Cast<WatchLine>().All(item =>
                item.State == "待重试" && item.Row.Pending && !item.Row.Failed) &&
                session.HistoryReads == 0 && session.Writes.Count == 0,
                "legacy deferred actions remain pending without counting as failures or starting network requests");
            resumed.Close();
            if (folder is not null)
            {
                var app = new TrayApp(store);
                RecentItem[] cards = [new("同名电影", 2024, null, null, 72), new("示例剧集", null, null, 4, 80),
                    new("另一部电影", 2019, null, null, 55)];
                var pending = new PendingMatches(store);
                pending.Observe(cards, cards);
                pending.SetDeleted(cards[2].Key, true);
                var recentWindow = app.CreateSettingsWindow();
                Render(recentWindow, 654, 659, null, "");
                var panel = (FrameworkElement)recentWindow.Content;
                Find<TabControl>(panel).Single().SelectedIndex = 2;
                Render(recentWindow, 654, 659, null, "");
                var picker = Find<MatchPicker>(panel).Single();
                var input = Find<TextBox>(panel).Single(t =>
                    System.Windows.Automation.AutomationProperties.GetName(t).StartsWith("Trakt 作品链接"));
                ((ContentControl)picker.Parent).Content = new MatchPicker(new Ui(), RatingSite.Trakt, input, cards[0].Title,
                    (_, _) => throw new Exception("unexpected search"), local:
                    [TraktSearch.Movie(71, cards[0].Title, 2024), TraktSearch.Movie(42, cards[0].Title, 1994)]);
                Render(recentWindow, 654, 659, null, "");
                Find<ListBox>(Find<MatchPicker>(panel).Single()).Single().SelectedIndex = 0;
                Render(recentWindow, 654, 659, folder, "recent");
                recentWindow.Close();
                app.Shutdown();
            }
        }
        finally { dir.Delete(true); }
    }

    internal static void WaitOnUi(Func<Task> action)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        var task = dispatcher.InvokeAsync(action).Task.Unwrap();
        _ = task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static void Render(Window window, int width, int height, string? folder, string name)
    {
        var body = (FrameworkElement)window.Content;
        body.Measure(new Size(width, height));
        body.Arrange(new Rect(0, 0, width, height));
        body.UpdateLayout();
        if (folder is null) return;
        // WPF resolves automatic DataGrid column widths on a deferred layout pass.
        if (window is WatchWindow)
        {
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            body.UpdateLayout();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        }
        bitmap.Render(drawing);
        bitmap.Render(body);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(folder);
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    public static Task RenderAsync(string folder)
    {
        var done = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try { CheckWindow((ok, message) => { if (!ok) throw new Exception(message); }, folder); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
