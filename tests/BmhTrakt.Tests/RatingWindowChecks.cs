using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
                    foreach (var kind in new[] { Kind.Movie, Kind.Episode, Kind.Season })
                    {
                        var draft = new Draft(new(kind, 1, "测试条目", Season: 2, Episode: 3));
                        store.SaveDraft(draft);
                        var window = app.CreateRatingWindow(draft);
                        var elements = Children(window).ToArray();
                        var buttons = elements.OfType<Button>().ToArray();
                        var stars = buttons.Where(b => AutomationProperties.GetName(b).EndsWith(" 星")).ToArray();
                        var submit = buttons.Single(b => Equals(b.Content, "提交评分"));
                        check(stars.Length == 10 && !submit.IsEnabled && buttons.Length == 12,
                            $"{kind} has one ten-star picker, a shared submit, and a save-draft action");
                        var comment = elements.OfType<TextBox>().SingleOrDefault();
                        check((comment is null) == (kind == Kind.Episode), $"{kind} only offers the applicable Douban comment");
                        if (comment is not null) comment.Text = "这一季的结尾很好。";
                        stars[8].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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
                    store.UpdateImdbCheck(waiting, target, null, null, confirmed: true);
                    pendingWindow.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    check(!review.IsEnabled && Equals(review.Content, "已提交"), "background confirmation refreshes the open editor");
                    pendingWindow.Close();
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

    private static void CheckInbox(string directory, Action<bool, string> check)
    {
        var path = Path.Combine(directory, "inbox.sqlite");
        var movie = new Draft(new(Kind.Movie, 11, "电影", Imdb: "tt0000011"), Stars: 9, DoubanDone: true);
        var episode = new Draft(new(Kind.Episode, 12, "单集", Season: 1, Episode: 2), Stars: 8, ImdbDone: true);
        var season = new Draft(new(Kind.Season, 13, "整季", Season: 1), Stars: 7, TraktDone: true, DoubanDone: true);
        var unrated = new Draft(new(Kind.Movie, 14, "尚未评分的电影"));
        static string[] Texts(Window window) => Children(window).OfType<TextBlock>().Select(t => t.Text).ToArray();
        using (var store = new LocalStore(path))
        {
            foreach (var draft in new[] { movie, episode, season, unrated }) store.SaveDraft(draft);
            var inbox = TrayApp.CreateInboxWindow(store, _ => { });
            var texts = Texts(inbox);
            check(texts.Contains(movie.Media.Label) && texts.Contains(episode.Media.Label) &&
                texts.Contains(unrated.Media.Label) && !texts.Contains(season.Media.Label),
                "the inbox keeps partial and unrated drafts and excludes a completed season");
            store.ConfirmWebRating(movie, RatingSite.Imdb, RatingSites.ImdbTitle(movie.Media.Imdb)!, null);
            inbox.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            texts = Texts(inbox);
            check(!texts.Contains(movie.Media.Label) && texts.Contains(episode.Media.Label),
                "the final website receipt removes a movie from an already open inbox");
            store.SaveRatingInput(episode, 8, "", true);
            store.Sent(store.Queue().Single());
            store.SaveDraft(unrated with { State = "skipped" });
            inbox.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            check(Texts(inbox).Contains("目前没有待评分条目。") && !Children(inbox).OfType<Button>().Any(),
                "a background Trakt receipt and a skip clear the open inbox");
            inbox.Close();
        }
        using var reopened = new LocalStore(path);
        var restored = TrayApp.CreateInboxWindow(reopened, _ => { });
        check(reopened.ReadDrafts().Count == 4 && !Children(restored).OfType<Button>().Any(),
            "completed ratings remain saved and stay out of a newly opened inbox after restart");
        restored.Close();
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
