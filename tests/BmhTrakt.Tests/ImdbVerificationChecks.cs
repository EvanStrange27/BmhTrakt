using System.IO;
using BmhTrakt;
using Microsoft.Data.Sqlite;

internal static class ImdbVerificationChecks
{
    public static void Run(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("BmhTrakt-imdb-");
        try
        {
            var path = Path.Combine(directory.FullName, "state.sqlite");
            var media = new Media(Kind.Episode, 21, "Example", Season: 1, Episode: 5, Imdb: "tt0000021");
            var draft = new Draft(media, Stars: 9, State: "pending", TraktDone: true);
            var target = RatingSites.ImdbTitle(media.Imdb)!;
            using (var first = new LocalStore(path))
            {
                first.SetAccount("test");
                first.Set("imdb:" + media.Key, media.Imdb);
                first.SaveDraft(draft);
                first.SaveDraft(new(media with { Id = 22 }, Stars: 6));
            }
            // Reproduce a serialized draft created before the receipt field existed.
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "UPDATE drafts SET payload=json_remove(payload,'$.ImdbCheck')";
                command.ExecuteNonQuery();
            }
            using (var store = new LocalStore(path))
            {
                var legacy = store.FindDraft(media.Key)!;
                check(legacy.ImdbCheck is { Legacy: true } && store.FindDraft("Episode:22")!.ImdbCheck is null &&
                    store.Queue().Count == 0, "only a previously attempted legacy rating is scheduled, without a write job");
                var attempt = new ImdbCheck(target, "ur0000123", DateTimeOffset.UtcNow, Guid.NewGuid());
                check(store.UpdateImdbCheck(legacy, target, "test", attempt), "the submission marker is durable before the page clicks");
                var pending = store.FindDraft(media.Key)!;
                var retry = TrayApp.AfterImdbCheck(attempt, new("unrated"), DateTimeOffset.UtcNow)!;
                check(!retry.CanSubmit && retry.Due > attempt.Due && store.UpdateImdbCheck(pending, target, "test", retry),
                    "a fresh empty control leaves a sent rating in read-only verification");
                check(TrayApp.AfterImdbCheck(retry, new("score", 7), retry.Due) is null &&
                    TrayApp.AfterImdbCheck(retry, new("score", 9), retry.Due) is null &&
                    !(retry with { Status = "different", WebsiteStars = 7 }).CanSubmit,
                    "any existing IMDb score completes verification and legacy differences never authorize an overwrite");
                store.SetAccount("second");
                check(!store.UpdateImdbCheck(pending, target, "test", null, 9), "an IMDb receipt cannot cross a Trakt account switch");
                store.SetAccount("test");
            }
            using var resumed = new LocalStore(path);
            var stored = resumed.FindDraft(media.Key)!;
            check(stored.ImdbCheck is { Legacy: false, Tries: 1 } && resumed.Queue().Count == 0, "reopening resumes the exact pending vote without queuing publication");
            var edited = resumed.SaveRatingInput(stored, 8, "", false);
            check(edited.ImdbCheck == stored.ImdbCheck && edited.ImdbCheck is { CanSubmit: false },
                "editing the remaining score cannot bypass an in-flight verification");
            var next = new ImdbCheck(target, "ur0000123", DateTimeOffset.UtcNow, Guid.NewGuid());
            resumed.UpdateImdbCheck(edited, target, "test", next);
            check(!resumed.UpdateImdbCheck(stored, target, "test", null, 9), "an older attempt cannot complete a newer one");
            var original = resumed.FindDraft(media.Key)!;
            resumed.UpdateImdbCheck(original, target, "test", next with { Tries = 1 });
            check(resumed.UpdateImdbCheck(original, target, "test", null, 7) &&
                resumed.FindDraft(media.Key) is { ImdbDone: true, ImdbStars: 7, Stars: 8, ImdbCheck: null },
                "an actual score wins over a concurrent inconclusive read of the same attempt");
        }
        finally { directory.Delete(true); }
    }
}
