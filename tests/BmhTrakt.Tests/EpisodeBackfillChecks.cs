using BmhTrakt;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

internal static class EpisodeBackfillChecks
{
    private static readonly RecentItem Card = new("Test show", null, 1, 3, 2.2);

    public static async Task RunAsync(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using var store = new LocalStore(Path.Combine(folder.FullName, "history.sqlite"));
            store.Set("client_id", "test");
            store.SetAccount("one", JsonSerializer.Serialize(new TraktToken("test", "refresh", DateTimeOffset.UtcNow.AddDays(1))));
            store.SetJson("title:" + Card.TitleKey, new Media(Kind.Episode, 10, Card.Title));
            using var api = new Api();
            using var http = new HttpClient(api);
            var reader = new Source();
            var runner = new SyncRunner(store, reader, new(store, http));
            var preview = await runner.RunAsync(ScanTrigger.Manual, default);
            check(preview?.Changes.Select(c => c.Media.Id).SequenceEqual([1, 2]) == true &&
                api.Posts.Count == 0 && store.ReadDrafts().Count == 0 && store.Get("seen_shows") is null,
                "first preview proposes earlier episodes without consuming the live baseline or prompting");
            runner.Live = true;
            api.FailHistory = true;
            var failed = await runner.RunAsync(ScanTrigger.Manual, default);
            check(failed?.TraktHealth == SyncHealth.TransferFailure && api.Posts.Count == 0 &&
                store.Get("baseline") is null && store.Get("seen_shows") is null && store.Queue().Count == 0,
                "missing Trakt history leaves the first observation available for retry");
            api.FailHistory = false;
            int prompts = 0;
            runner.DraftsChanged += () =>
            {
                foreach (var draft in store.ReadPendingRatings(DateTimeOffset.UtcNow).Where(d => d.State == "new"))
                {
                    prompts++;
                    store.SaveDraft(draft with { State = "pending" });
                }
            };
            api.DelayHistoryOnce = true;
            var live = await runner.RunAsync(ScanTrigger.Manual, default);
            check(live?.Read.Success == true && api.Posts.SequenceEqual([1, 2]) && api.Preflight.SequenceEqual([1, 2]) &&
                !api.DelayHistoryOnce && prompts == 2 && store.Queue().Count == 0 && store.FindDraft("Episode:3") is null &&
                store.FindDraft("Episode:1") is { TraktStars: 8, TraktDone: true } &&
                store.GetJson<ListedItem[]>("baseline") is [{ Media.Id: 3, Progress: 2.2 }],
                "check then write only missing prior episodes and invite each once after readback, preserving votes");
            await runner.RunAsync(ScanTrigger.Manual, default);
            reader.Items = [];
            await runner.RunAsync(ScanTrigger.Scheduled, default);
            reader.Items = [Card];
            api.History.Clear();
            var again = await runner.RunAsync(ScanTrigger.Manual, default);
            check(again?.Changes.All(c => !c.Inferred) == true && api.Posts.Count == 2 && prompts == 2,
                "disappearing cards and rescans never repeat the first-read backfill");

            store.SetAccount("two");
            api.Owner = "two";
            api.History[1] = DateTimeOffset.UtcNow.AddDays(-30);
            var second = await runner.RunAsync(ScanTrigger.Manual, default);
            check(second?.Changes is [{ Media.Id: 2, Inferred: true }] && api.Posts.SequenceEqual([1, 2, 2]) &&
                store.ReadPendingRatings(DateTimeOffset.UtcNow) is [{ Media.Id: 2 }] && prompts == 3,
                "history is checked beyond seven days and show tracking is account scoped");

            store.SetAccount("legacy");
            api.Owner = "legacy";
            api.History.Clear();
            var oldHead = new Media(Kind.Episode, 3, Card.Title, ShowId: 10, Season: 1, Episode: 3);
            store.SaveRound([new(oldHead, 2.2)], [], DateTimeOffset.UtcNow);
            var existing = await runner.RunAsync(ScanTrigger.Manual, default);
            check(existing?.Changes.Count == 0 && api.Posts.Count == 3, "upgrading preserves existing series baselines");
            var unrelated = new Media(Kind.Movie, 700, "Other film");
            store.SaveRound(null, [new(unrelated, 42, false)], DateTimeOffset.UtcNow);
            var plan = await runner.BackfillAsync(oldHead.Key, null, default);
            check(plan?.Missing.Select(m => m.Id).SequenceEqual([1, 2]) == true &&
                await runner.BackfillAsync(oldHead.Key, new string('0', 64), default) is null &&
                await runner.BackfillAsync("Episode:2", null, default) is null && api.Posts.Count == 3,
                "a targeted preview, invalid plan or different head cannot write anything");
            api.History[1] = DateTimeOffset.UtcNow.AddDays(-8);
            check(await runner.BackfillAsync(oldHead.Key, plan!.Plan, default) is null && api.Posts.Count == 3,
                "a changed missing set invalidates the approved plan");
            var revised = await runner.BackfillAsync(oldHead.Key, null, default);
            var result = await runner.BackfillAsync(oldHead.Key, revised!.Plan, default);
            check(result is { Confirmed: 1, Notified: 1 } && api.Posts.SequenceEqual([1, 2, 2, 2]) &&
                store.Queue() is [{ Media.Id: 700 }] && prompts == 4,
                "scoped repair verifies a single series and never drains unrelated jobs");
        }
        finally { folder.Delete(true); }
    }

    private sealed class Source : IRecentSource
    {
        public RecentItem[] Items = [Card];
        public ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false) => new(true, "OK", Items);
        public Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger, Func<CancellationToken, Task<string[]>> aliases,
            Func<bool> live, Action opening, uint? input, CancellationToken stop) => throw new InvalidOperationException();
    }

    private sealed class Api : HttpMessageHandler
    {
        public readonly List<int> Posts = [], Preflight = [];
        public readonly Dictionary<int, DateTimeOffset> History = [];
        public bool FailHistory;
        public bool DelayHistoryOnce;
        public string Owner = "one";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var show = new { title = Card.Title, ids = new { trakt = 10 }, status = "ended" };
            object Episode(int id) => new { ids = new { trakt = id }, season = 1, number = id,
                first_aired = "2025-01-01T00:00:00Z", episode_type = "standard" };
            var path = request.RequestUri!.AbsolutePath;
            object body;
            switch (path)
            {
                case "/users/settings": body = new { user = new { ids = new { slug = Owner } } }; break;
                case "/sync/last_activities":
                    body = new { movies = new { watched_at = "A", rated_at = "A" }, seasons = new { rated_at = "A" },
                        episodes = new { watched_at = string.Join("-", History.Keys), rated_at = "A" } };
                    break;
                case "/shows/10": body = show; break;
                case "/shows/10/seasons":
                    body = new[] { new { number = 1, ids = new { trakt = 12 }, episode_count = 4,
                        episodes = Enumerable.Range(1, 4).Select(Episode) } }; break;
                case "/sync/history/episodes":
                    if (FailHistory) return new(HttpStatusCode.ServiceUnavailable);
                    if (DelayHistoryOnce && Posts.Count > 0 && request.RequestUri.Query.Contains("start_at="))
                    {
                        DelayHistoryOnce = false;
                        body = Array.Empty<object>();
                        break;
                    }
                    body = History.Select(p => new { watched_at = p.Value, show, episode = Episode(p.Key) }); break;
                case "/sync/ratings/episodes": body = new[] { new { episode = Episode(1), rating = 8 } }; break;
                case "/sync/history/movies" or "/sync/ratings/movies" or "/sync/ratings/seasons" or
                    "/sync/playback/movies" or "/sync/playback/episodes": body = Array.Empty<object>(); break;
                case "/scrobble/pause": body = new { action = "pause" }; break;
                case "/sync/history/episodes/1" or "/sync/history/episodes/2":
                    var id = int.Parse(path.Split('/').Last());
                    Preflight.Add(id);
                    body = History.ContainsKey(id) ? new object[] { new { episode = Episode(id) } } : Array.Empty<object>();
                    break;
                case "/sync/history":
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop)))
                    {
                        var row = json.RootElement.GetProperty("episodes")[0];
                        var target = row.GetProperty("ids").GetProperty("trakt").GetInt32();
                        Posts.Add(target);
                        History.Add(target, row.GetProperty("watched_at").GetDateTimeOffset());
                    }
                    body = new { added = new { episodes = 1 } }; break;
                default: throw new InvalidOperationException(path);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }
}
