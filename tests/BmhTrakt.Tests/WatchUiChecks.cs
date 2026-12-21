using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
            WatchController Create() => new(store, runner, trakt, _ => gate, default);
            store.SetAccount(WatchChecks.Accounts.Trakt);
            var empty = new WatchWindow(Create(), () => { });
            Render(empty, 1000, 680, folder, "empty");
            check(Find<Button>((DependencyObject)empty.Content).Any(button =>
                Equals(button.Content, "扫描全部记录") && button.IsEnabled), "first launch offers a read-only scan");
            empty.Close();

            var storage = new WatchStorage(store);
            var snapshot = WatchChecks.Empty();
            var movie = WatchChecks.Movie;
            snapshot.Douban["1889243"] = new("1889243", "星际穿越", "entry", true, WatchChecks.Now, 5);
            snapshot.Imdb["tt0111161"] = new("tt0111161", "肖申克的救赎", "movie", true, WatchChecks.Now.AddDays(-2), 9);
            var catalog = WatchChecks.Movies();
            catalog.Titles["Movie:90"] = new(Kind.Movie, 90, "肖申克的救赎", 1994, Imdb: "tt0111161");
            snapshot.Imdb["tt0108778"] = new("tt0108778", "老友记", "series", true, WatchChecks.Now.AddDays(-1));
            for (int n = 0; n < 1200; n++)
            {
                var ep = new Media(Kind.Episode, 300 + n, "示例剧集", 2020, 51, 1 + n / 20, n % 20 + 1, $"tt{320000 + n}");
                snapshot.Trakt[ep.Key] = new(ep, WatchChecks.Now.AddDays(-n - 3));
                snapshot.Imdb[ep.Imdb!] = new(ep.Imdb!, ep.Title, "episode", true, WatchChecks.Now.AddDays(-n - 3), 8);
            }
            storage.Save(snapshot);
            storage.Save(snapshot.Accounts, catalog);
            storage.Activate(snapshot.Accounts);
            var controller = Create();
            var window = new WatchWindow(controller, () => { });
            Render(window, 1040, 720, folder, "review");
            var content = (DependencyObject)window.Content;
            var table = Find<DataGrid>(content).Single();
            check(table.Items.Count == 1203 && Find<DataGridRow>(table).Count() < 50, "virtualize preview rows");
            table.SelectedIndex = 0;
            var exclude = Find<Button>(content).Single(button => Equals(button.Content, "排除"));
            exclude.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(controller.View!.Rows.Count(row => row.Excluded) == 1, "exclude a preview row locally");
            Find<TextBox>(content).Single().Text = "tt0111161";
            check(table.Items.Count == 1 && ((WatchLine)table.Items[0]).Row.Key == "Movie:90", "filter by IMDb ID");
            Find<TextBox>(content).Single().Text = "";
            window.Close();
            var small = new WatchWindow(controller, () => { });
            Render(small, 822, 525, folder, "small");
            small.Close();
        }
        finally { dir.Delete(true); }
    }

    private static void Render(Window window, int width, int height, string? folder, string name)
    {
        var body = (FrameworkElement)window.Content;
        body.Measure(new Size(width, height));
        body.Arrange(new Rect(0, 0, width, height));
        body.UpdateLayout();
        if (folder is null) return;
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
