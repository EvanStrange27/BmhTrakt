using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using BmhTrakt;

internal static class RatingWindowChecks
{
    public static Task RunAsync(Action<bool, string> check)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var directory = Directory.CreateTempSubdirectory("BmhTrakt-form-");
            try
            {
                CheckInbox(directory.FullName, check);
                using var store = new LocalStore(Path.Combine(directory.FullName, "test.sqlite"));
                // Construct the WPF controls without showing windows or starting the tray.
                var app = new TrayApp(store);
                try
                {
                    AgentChecks.CheckCommands(app, store, check);
                    SettingsWindowChecks.Run(app, store, check);
                    WatchUiChecks.CheckWindow(check);
                    foreach (var kind in new[] { Kind.Movie, Kind.Episode, Kind.Season })
                    {
                        string title = kind == Kind.Movie ? "测试条目" : new string('长', 30);
                        var draft = new Draft(new(kind, 1, title, Season: 2, Episode: 3));
                        store.SaveDraft(draft);
                        var window = app.CreateRatingWindow(draft);
                        var elements = Children(window).ToArray();
                        CheckAudience(window, draft.Media, elements, check);
                        var buttons = elements.OfType<Button>().ToArray();
                        var stars = buttons.Where(b => AutomationProperties.GetName(b).EndsWith(" 星")).ToArray();
                        var submit = buttons.Single(b => Equals(b.Content, "提交评分"));
                        check(stars.Length == 10 && !submit.IsEnabled && buttons.Length == 12,
                            $"{kind} has one ten-star picker, a shared submit, and a save-draft action");
                        var picker = (UniformGrid)stars[0].Parent;
                        picker.Measure(new Size(310, 100));
                        picker.Arrange(new Rect(0, 0, 310, picker.DesiredSize.Height));
                        check(stars.Count(s => s.IsTabStop) == 1 && stars.All(s => s.ActualWidth >= 28 &&
                            s.TranslatePoint(new Point(), picker).Y == stars[0].TranslatePoint(new Point(), picker).Y),
                            $"{kind} keeps all ten stars on one line with a single tab stop at narrow widths");
                        stars[5].RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
                            { RoutedEvent = Mouse.MouseEnterEvent });
                        check(stars.Count(s => Equals(s.Content, "★")) == 6 && !submit.IsEnabled,
                            $"{kind} previews a hovered score without accepting it");
                        var comment = elements.OfType<TextBox>().SingleOrDefault();
                        check((comment is null) == (kind == Kind.Episode), $"{kind} only offers the applicable Douban comment");
                        if (comment is not null) comment.Text = "这一季的结尾很好。";
                        stars[8].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        check(stars[8].IsTabStop && AutomationProperties.GetItemStatus(stars[8]) == "已选中" &&
                            stars.Count(s => Equals(s.Content, "★")) == 9, $"{kind} exposes the active score to keyboard and assistive tools");
                        var texts = elements.OfType<TextBlock>().Select(x => x.Text).ToArray();
                        check(submit.IsEnabled && texts.Contains("9/10  ·  待提交") &&
                            texts.Contains("5/5  ·  待提交") == (kind != Kind.Episode), $"{kind} previews the actual scores");
                        submit.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        check(store.FindDraft(draft.Media.Key) is { Stars: 9 } saved &&
                            saved.Comment == (comment?.Text ?? "") && store.Queue().Count == 0,
                            $"{kind} preview mode saves the single input without publishing");
                        window.Close();
                    }
                    var target = RatingSites.ImdbTitle("tt0000023")!;
                    var waiting = new Draft(new(Kind.Episode, 23, "Test episode", Season: 1, Episode: 3, Imdb: "tt0000023"),
                        Stars: 8, State: "pending", TraktDone: true, ImdbCheck: new(target, "ur0000123", DateTimeOffset.UtcNow, Guid.NewGuid()));
                    store.SaveDraft(waiting);
                    var pendingWindow = app.CreateRatingWindow(waiting);
                    var review = Children(pendingWindow).OfType<Button>().Single(b => Equals(b.Content, "核对 IMDb 评分"));
                    check(review.IsEnabled && Children(pendingWindow).OfType<TextBlock>().Any(t => t.Text.Contains("已发送，待 IMDb 确认")),
                        "a reopened uncertain rating offers a read-only check");
                    store.UpdateImdbCheck(waiting, target, null, null, confirmedStars: 6);
                    pendingWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    check(!review.IsEnabled && Equals(review.Content, "已评分") &&
                        Children(pendingWindow).OfType<TextBlock>().Any(t => t.Text == "已评分 6/10"),
                        "background confirmation refreshes the open editor with the actual score");
                    pendingWindow.Close();

                    var partial = new Draft(new(Kind.Movie, 31, "已有豆瓣评分"),
                        DoubanUrl: "https://movie.douban.com/subject/31/");
                    store.SaveDraft(partial);
                    store.ConfirmWebRating(partial, RatingSite.Douban, partial.DoubanUrl!, null, 3);
                    var editor = app.CreateRatingWindow(partial);
                    var controls = Children(editor).ToArray();
                    var remaining = controls.OfType<Button>().Single(button => Equals(button.Content, "提交剩余平台"));
                    check(!remaining.IsEnabled && !controls.OfType<TextBox>().Single().IsEnabled &&
                        controls.OfType<TextBlock>().Any(t => t.Text == "已评分 3/5") &&
                        RatingInboxList.Status(store.FindDraft(partial.Media.Key)!).Contains("豆瓣 已评分 3/5"),
                        "an existing Douban rating is visible without any star selection and the comment cannot be overwritten");
                    controls.OfType<Button>().Single(b => AutomationProperties.GetName(b) == "10 星")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    check(remaining.IsEnabled && controls.OfType<TextBlock>().Any(t => t.Text == "已评分 3/5") &&
                        controls.OfType<TextBlock>().Any(t => t.Text == "10/10  ·  待提交"),
                        "picking a new score changes only the missing platform");
                    editor.Close();

                    store.Set("live", "1");
                    var noMatch = new Draft(new(Kind.Movie, 32, "需匹配的电影"), ImdbDone: true, ImdbStars: 8);
                    store.SaveDraft(noMatch);
                    var unmapped = app.CreateRatingWindow(noMatch);
                    unmapped.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                    check(Children(unmapped).OfType<TextBlock>().SelectMany(label => label.Inlines.OfType<Hyperlink>())
                        .Any(link => link.Inlines.OfType<Run>().Any(r => r.Text == "匹配条目并查询评分")) &&
                        store.Queue().Count == 0, "unmapped movies offer a read-only match before choosing a score");
                    unmapped.Close();
                }
                finally { app.Shutdown(); Dispatcher.CurrentDispatcher.InvokeShutdown(); }
                result.TrySetResult();
            }
            catch (Exception error) { result.TrySetException(error); }
            finally { directory.Delete(true); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static void CheckAudience(Window window, Media media, DependencyObject[] elements, Action<bool, string> check)
    {
        var panel = elements.OfType<AudienceRatingPanel>().SingleOrDefault();
        check((panel is not null) == (media.Kind != Kind.Movie), $"{media.Kind} uses the applicable audience header");
        if (panel is null) return;
        var ids = Children(panel).OfType<TextBlock>().ToDictionary(AutomationProperties.GetAutomationId);
        var expected = media.Kind == Kind.Episode ? new[] { "AudienceTrakt", "AudienceImdb" }
            : new[] { "AudienceTrakt", "AudienceImdb", "AudienceDouban" };
        check(ids.Keys.SequenceEqual(expected), $"{media.Kind} has one audience row per applicable source");
        var badge = ((Grid)ids["AudienceImdb"].Parent).Children.OfType<Image>().Single();
        check(badge.Source.Width == badge.Source.Height && badge.Stretch == Stretch.Uniform &&
            Children(panel).OfType<Image>().All(icon => icon.Width == 24 && icon.Height == 24),
            $"{media.Kind} uses equally sized square badges, including the shared IMDb logo");
        var container = (Grid)panel.Parent;
        double width = window.MinWidth - 52;
        container.Measure(new Size(width, 710));
        container.Arrange(new Rect(0, 0, width, container.DesiredSize.Height));
        var title = elements.OfType<TextBlock>().Single(text => text.Text == media.Label);
        check(title.ActualHeight > title.FontSize * 2 && title.ActualWidth <= width - panel.Width,
            $"{media.Kind} wraps a long title beside the audience rows at minimum width");

        if (media.Kind == Kind.Season)
        {
            var pending = ids["AudienceDouban"].Inlines.OfType<Hyperlink>().Single();
            check(pending.IsEnabled && pending.Inlines.OfType<Run>().Single().Text == "待匹配",
                "unmapped seasons show an inline Douban match action");
            panel.LoadAsync(RatingSite.Douban, () => Task.FromResult<AudienceScore?>(new(null)), default).GetAwaiter().GetResult();
            check(ids["AudienceDouban"].Text == "暂无评分", "a known Douban season can report no votes");
        }
        panel.LoadAsync(RatingSite.Trakt, () => Task.FromException<AudienceScore?>(new IOException()), default).GetAwaiter().GetResult();
        int? count = media.Kind == Kind.Season ? 8 : null;
        panel.LoadAsync(RatingSite.Imdb, () => Task.FromResult<AudienceScore?>(new(8.75m, count)), default).GetAwaiter().GetResult();
        check(ids["AudienceTrakt"].Text == "暂不可用" && ids["AudienceImdb"].Text == "8.8" &&
            Equals(((Grid)ids["AudienceImdb"].Parent).ToolTip,
                media.Kind == Kind.Season ? "IMDb 本季单集均分（8 集参与计算）" : "IMDb 观众评分"),
            $"{media.Kind} renders a one-decimal score and isolates a failed provider");
        container.Measure(new Size(width, 710));
        container.Arrange(new Rect(0, 0, width, container.DesiredSize.Height));
        container.UpdateLayout();
        double iconX = badge.TranslatePoint(new Point(), panel).X;
        check(ids.Values.All(value =>
        {
            var icon = ((Grid)value.Parent).Children.OfType<Image>().Single();
            double left = icon.TranslatePoint(new Point(), panel).X;
            double gap = value.TranslatePoint(new Point(), panel).X - left - icon.ActualWidth;
            return Math.Abs(left - iconX) < 0.5 && Math.Abs(gap - 8) < 0.5;
        }), $"{media.Kind} keeps the aligned icons eight pixels from their scores, even with a longer status");

        using var stop = new CancellationTokenSource();
        var pendingRead = new TaskCompletionSource<AudienceScore?>();
        var loading = panel.LoadAsync(RatingSite.Trakt, () => pendingRead.Task, stop.Token);
        stop.Cancel();
        pendingRead.SetResult(new(8.4m));
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        loading.GetAwaiter().GetResult();
        check(ids["AudienceTrakt"].Text == "加载中…", $"{media.Kind} suppresses an arriving result after cancellation");
        var refresh = new TaskCompletionSource<AudienceScore?>();
        var refreshing = panel.LoadAsync(RatingSite.Imdb, () => refresh.Task, default, new(8.4m));
        check(ids["AudienceImdb"].Text == "8.4", $"{media.Kind} displays cached score before refresh completes");
        refresh.SetException(new IOException());
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        refreshing.GetAwaiter().GetResult();
        check(ids["AudienceImdb"].Text == "8.4", $"{media.Kind} keeps cached score after refresh fails");
    }

    private static void CheckInbox(string directory, Action<bool, string> check)
    {
        var path = Path.Combine(directory, "inbox.sqlite");
        var movie = new Draft(new(Kind.Movie, 11, "电影", Imdb: "tt0000011"), Stars: 9, DoubanDone: true);
        var episode = new Draft(new(Kind.Episode, 12, "单集", Season: 1, Episode: 2), Stars: 8, ImdbDone: true);
        var season = new Draft(new(Kind.Season, 13, "整季", Season: 1), Stars: 7, TraktDone: true, DoubanDone: true);
        var unrated = new Draft(new(Kind.Movie, 14, "尚未评分的电影"));
        static string[] Labels(ListBox list) => list.Items.Cast<Draft>().Select(draft => draft.Media.Label).ToArray();
        using (var store = new LocalStore(path))
        {
            var drafts = new[] { movie, episode, season, unrated };
            foreach (var draft in drafts) store.SaveDraft(draft);
            store.SetJson("rating_history", new RatingHistory("movies", "episodes",
                drafts.ToDictionary(draft => draft.Media.Key, _ => DateTimeOffset.UtcNow.AddHours(-1))));
            var inbox = TrayApp.CreateInboxWindow(store, _ => { });
            var list = Children(inbox).OfType<ListBox>().Single();
            var texts = Labels(list);
            check(texts.Contains(movie.Media.Label) && texts.Contains(episode.Media.Label) &&
                texts.Contains(unrated.Media.Label) && !texts.Contains(season.Media.Label),
                "the inbox keeps partial and unrated drafts and excludes a completed season");
            var search = Children(inbox).OfType<TextBox>().Single();
            search.Text = "单集";
            check(Labels(list).SequenceEqual([episode.Media.Label]), "the rating search filters by title in place");
            search.Text = "未命中";
            check(list.Items.Count == 0 && list.Visibility == Visibility.Collapsed,
                "a search with no results hides only the visible queue");
            search.Clear();
            check(Labels(list).SequenceEqual(texts), "clearing the search restores pending items in watch order");
            store.ConfirmWebRating(movie, RatingSite.Imdb, RatingSites.ImdbTitle(movie.Media.Imdb)!, null, 8);
            inbox.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            texts = Labels(list);
            check(!texts.Contains(movie.Media.Label) && texts.Contains(episode.Media.Label),
                "the final website receipt removes a movie from an already open inbox");
            check(Children(inbox).OfType<TextBlock>().Any(label => label.Text.Contains("IMDb 已评分 8/10") &&
                label.Text.Contains("豆瓣 已评分 5/5")), "the inbox shows both native scores as the completed card leaves");
            store.SaveRatingInput(episode, 8, "", true);
            store.Sent(store.Queue().Single());
            store.SaveDraft(unrated with { State = "skipped" });
            inbox.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            check(list.Items.Count == 0 && Children(inbox).OfType<TextBlock>().Any(
                    text => text.Text == "目前没有待评分条目。" && text.Visibility == Visibility.Visible),
                "a background Trakt receipt and a skip clear the open inbox");
            inbox.Close();
        }
        using var reopened = new LocalStore(path);
        var restored = TrayApp.CreateInboxWindow(reopened, _ => { });
        check(reopened.ReadDrafts().Count == 4 && Children(restored).OfType<ListBox>().Single().Items.Count == 0,
            "completed ratings remain saved and stay out of a newly opened inbox after restart");
        restored.Close();

        var history = Enumerable.Range(100, 7001).Select(id => new Media(Kind.Movie, id, $"电影 {id}")).ToArray();
        var oldest = DateTimeOffset.UtcNow.AddDays(-1);
        reopened.ImportRatingHistory(new("movies", "episodes", history.ToDictionary(media => media.Key, media => oldest.AddSeconds(media.Id))),
            null, history, new Dictionary<string, int>());
        Draft? opened = null;
        int lookups = 0;
        CancellationToken lookupToken = default;
        var large = TrayApp.CreateInboxWindow(reopened, draft => opened = draft, (_, _, stop) =>
        {
            lookupToken = stop;
            lookups++;
            return Task.FromResult<string?>(null);
        });
        var grid = (Grid)large.Content;
        grid.Measure(new Size(550, 710));
        grid.Arrange(new Rect(0, 0, 550, 710));
        grid.UpdateLayout();
        var backlog = Children(large).OfType<ListBox>().Single();
        check(backlog.Items.Count == history.Length && backlog.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem &&
            backlog.ItemContainerGenerator.ContainerFromIndex(history.Length - 1) is null && lookups is > 0 and < 100,
            "a full history backlog realizes only nearby cards");
        var first = (ListBoxItem)backlog.ItemContainerGenerator.ContainerFromIndex(0);
        Children((Border)first.Content).OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        check(opened?.Media.Key == history[^1].Key, "a realized card opens the correct newest rating");
        large.Close();
        check(lookupToken.IsCancellationRequested, "closing the inbox cancels outstanding personal rating requests");
    }

    private static IEnumerable<DependencyObject> Children(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }
}
