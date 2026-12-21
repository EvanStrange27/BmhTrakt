using System.IO;
using System.Windows.Threading;
using BmhTrakt;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

internal static class RatingNoticeChecks
{
    public static Task RunLiveAsync()
    {
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await CheckNoticeCenterAsync();
                    outcome.TrySetResult();
                }
                catch (Exception error) { outcome.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return outcome.Task;
    }

    private static async Task CheckNoticeCenterAsync()
    {
        var directory = Directory.CreateTempSubdirectory("BmhTrakt-notification-");
        var manager = AppNotificationManager.Default;
        const string label = "BmhTrakt 评分通知验证";
        string group = RatingNotifications.Group;
        int id = Random.Shared.Next(100_000_000, 999_999_990);
        var episode = new Draft(new(Kind.Episode, id, "评分通知验证", Imdb: "tt0000023"),
            Stars: 8, State: "pending", TraktDone: true,
            ImdbCheck: new(RatingSites.ImdbTitle("tt0000023")!, null, DateTimeOffset.UtcNow, Guid.NewGuid()));
        var other = new Draft(new(Kind.Movie, id + 1, "评分通知验证"), State: "pending");
        var completed = new Draft(new(Kind.Movie, id + 2, "评分通知验证"),
            Stars: 8, State: "pending", ImdbDone: true, DoubanDone: true);
        var notices = new[]
        {
            (RatingNotifications.Tag(episode.Media), group),
            (RatingNotifications.Tag(other.Media), group),
            (RatingNotifications.Tag(completed.Media), group),
            (RatingNotifications.Tag(episode.Media), "sync")
        };

        manager.Register();
        try
        {
            foreach (var leftOver in (await manager.GetAllAsync()).Where(item => item.Payload.Contains(label, StringComparison.Ordinal)))
                await manager.RemoveByIdAsync(leftOver.Id);
            using var store = new LocalStore(Path.Combine(directory.FullName, "state.sqlite"));
            foreach (var draft in new[] { episode, other, completed }) store.SaveDraft(draft);
            foreach (var (tag, category) in notices)
            {
                var toast = new AppNotificationBuilder().AddText(label).BuildNotification();
                toast.Tag = tag;
                toast.Group = category;
                toast.SuppressDisplay = true;
                manager.Show(toast);
            }
            await ExpectAsync(notices);
            using var cleanup = new RatingNotifications(store, Dispatcher.CurrentDispatcher);
            await ExpectAsync([notices[0], notices[1], notices[3]]);
            if (!store.UpdateImdbCheck(episode, episode.ImdbCheck!.Target, null, null, confirmedStars: 8))
                throw new InvalidOperationException("The simulated final IMDb confirmation was rejected.");
            await ExpectAsync([notices[1], notices[3]]);
            Console.WriteLine("Windows Notification Center verified: startup cleanup, partial retention, final removal, and unrelated notifications retained.");
        }
        finally
        {
            foreach (var (tag, category) in notices) await manager.RemoveByTagAndGroupAsync(tag, category);
            manager.Unregister();
            directory.Delete(true);
        }

        async Task ExpectAsync((string, string)[] expected)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                var found = (await manager.GetAllAsync()).Select(item => (item.Tag, item.Group)).Intersect(notices).ToHashSet();
                if (found.SetEquals(expected)) return;
                await Task.Delay(100);
            }
            throw new InvalidOperationException("Windows Notification Center did not reach the expected set of notifications.");
        }
    }
}
