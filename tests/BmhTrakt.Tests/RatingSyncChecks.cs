using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using BmhTrakt;

internal static class RatingSyncChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(directory, "state.sqlite");
            using var api = new Api();
            using var http = new HttpClient(api);
            var source = new Source();
            using (var store = new LocalStore(path))
            {
                store.Set("client_id", "test");
                store.SetAccount("one", JsonSerializer.Serialize(new TraktToken("test", "refresh", DateTimeOffset.UtcNow.AddDays(1))));
                var movies = new[] { Film(31, "本机已有历史"), Film(34, "程序写入续播"), Film(41, "两端都有") };
                var finale = new Media(Kind.Episode, 71, "本机剧集", ShowId: 70, Season: 1, Episode: 3,
                    SeasonId: 72, EpisodeType: "season_finale");
                source.Items = [.. movies.Select(movie => Card(movie, 95)), Card(finale, 75)];
                foreach (var (card, media) in source.Items.Zip(movies.Append(finale with { Id = 70 })))
                    store.SetJson("title:" + card.TitleKey, media);
                store.SaveRound([.. movies.Select(movie => new ListedItem(movie, 95)), new(finale, 75)], [], DateTimeOffset.UtcNow);
                store.SetJson("resume_writes", new Dictionary<string, ResumeWrite> { ["Movie:34"] = new(95, 95) });
                store.SaveDraft(new(Film(42, "跳过"), State: "skipped"));
                store.SaveDraft(new(Episode(52), Stars: 8, State: "pending", ImdbDone: true));
                var runner = new SyncRunner(store, source, new(store, http));
                await runner.RunAsync(ScanTrigger.Scheduled, default);
                check(store.ReadDrafts().Count == 2 && store.Get("rating_history") is null &&
                    api.Count("/sync/ratings/movies") == 0, "preview does not read personal ratings or create backfill drafts");

                runner.Live = true;
                api.FailRatings = true;
                var local = await runner.RunAsync(ScanTrigger.Scheduled, default);
                check(local!.Message.Contains("个人评分待重试") && store.FindDraft("Movie:31") is { State: "pending" } &&
                    store.FindDraft("Episode:71") is { State: "pending" } && store.FindDraft("Season:72") is { State: "pending" } &&
                    store.FindDraft("Movie:34") is null && store.Get("rating_history") is null && api.Writes == 0,
                    "an old baseline can backfill local threshold completions and a finale during a cloud rating failure");

                var matching = new Draft(Episode(53), Stars: 8, State: "pending", ImdbDone: true);
                store.SaveDraft(matching);
                store.SaveRatingInput(matching, 8, "", true);
                source.FailManualPreparation = true;
                api.FailRatings = false;
                var cloud = await runner.RunAsync(ScanTrigger.Manual, default);
                check(!cloud!.Read.Success && store.FindDraft("Movie:41") is { Stars: 6, State: "pending", TraktDone: false } &&
                    store.FindDraft("Episode:51") is { Stars: 9, State: "pending", TraktDone: true, ImdbDone: false } &&
                    store.FindDraft("Season:61") is { Stars: 7, State: "pending", TraktDone: true, DoubanDone: false },
                    "Trakt backfills a rated film, episode and season even when the local player cannot be read");
                check(store.FindDraft("Movie:42") is { State: "skipped", Stars: null } &&
                    store.FindDraft("Episode:52") is { Stars: 8, TraktDone: false, ImdbDone: true } &&
                    store.FindDraft("Episode:53")?.FullyPublished() == true && store.Queue().Count == 0 &&
                    api.Writes == 0 && store.ReadDrafts().All(draft => draft.State != "new"),
                    "existing drafts and explicit skips are preserved, and a confirmed score cancels a redundant upload");
                check(api.Count("/sync/history/movies") == 2 && api.Count("/shows/50/seasons/1/info") == 1,
                    "history follows pagination and resolves a season's exact ID once");

                int ratingReads = api.Count("/sync/ratings/movies");
                int draftCount = store.ReadDrafts().Count;
                source.FailManualPreparation = false;
                api.NewHistory = true;
                await runner.RunAsync(ScanTrigger.PlaybackExit, default);
                check(store.ReadDrafts().Count == draftCount + 2 &&
                    store.FindDraft("Movie:43") is { State: "new", Stars: null } &&
                    store.FindDraft("Episode:54") is { State: "new", Stars: null } &&
                    api.Count("/sync/ratings/movies") == ratingReads && api.Writes == 0,
                    "new cloud completions invite once, with unchanged personal ratings reused and no watch uploads");
                foreach (var draft in store.ReadDrafts().Where(draft => draft.State == "new"))
                    store.SaveDraft(draft with { State = "pending" });
                store.SetAccount("two");
                check(store.Get("rating_history") is null && store.Get("cloud_watched_movies") is null &&
                    store.Get("cloud_personal_ratings") is null && store.ReadDrafts().Count == 0,
                    "cloud history, personal scores and drafts remain separate across accounts");
                store.SetAccount("one");
                check(store.ReadDrafts().Count == draftCount + 2 && store.Get("rating_history") is not null,
                    "switching back restores previously imported drafts and their history checkpoint");
            }

            using var restored = new LocalStore(path);
            int historyReads = api.Count("/sync/history/episodes") + api.Count("/sync/history/movies");
            var reopened = new SyncRunner(restored, source, new(restored, http));
            await reopened.RunAsync(ScanTrigger.Scheduled, default);
            check(restored.ReadDrafts().All(draft => draft.State != "new") && restored.Queue().Count == 0 &&
                api.Count("/sync/history/episodes") + api.Count("/sync/history/movies") == historyReads,
                "restart with the same cloud revision neither reloads history nor reopens invitations");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static Media Film(int id, string title) => new(Kind.Movie, id, title);
    private static Media Episode(int id) => new(Kind.Episode, id, "Trakt show", ShowId: 50, Season: 1, Episode: id - 48);
    private static RecentItem Card(Media media, double progress) =>
        new(media.Title, media.Year, media.Season, media.Episode, progress);

    private sealed class Source : IRecentSource
    {
        public RecentItem[] Items = [];
        public bool FailManualPreparation;
        public IDisposable? BeginManualScan(CancellationToken stop) =>
            FailManualPreparation ? throw new InvalidOperationException("本机客户端不可用") : null;
        public ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false) =>
            new(true, "OK", Items);
        public Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger, Func<CancellationToken, Task<string[]>> aliases,
            Func<bool> live, Action opening, uint? input, CancellationToken stop) =>
            throw new InvalidOperationException("Unexpected playback import");
    }

    private sealed class Api : HttpMessageHandler
    {
        private readonly List<string> requests = [];
        public bool FailRatings;
        public bool NewHistory;
        public int Writes { get; private set; }
        public int Count(string path) => requests.Count(request => request == path);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            string path = request.RequestUri!.AbsolutePath;
            bool secondPage = request.RequestUri.Query.Contains("page=2", StringComparison.Ordinal);
            requests.Add(path);
            if (request.Method != HttpMethod.Get) Writes++;
            if (FailRatings && path == "/sync/ratings/seasons") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            string watchRevision = NewHistory ? "new" : "old";
            object body = path switch
            {
                "/sync/last_activities" => new
                {
                    movies = new { watched_at = watchRevision, rated_at = "movies" },
                    episodes = new { watched_at = watchRevision, rated_at = "episodes" },
                    seasons = new { rated_at = "seasons" }
                },
                "/sync/history/movies" when secondPage => NewHistory ? new[] { MovieHistory(42), MovieHistory(43) } : new[] { MovieHistory(42) },
                "/sync/history/movies" => new[] { MovieHistory(41) },
                "/sync/history/episodes" => NewHistory
                    ? new[] { EpisodeHistory(51), EpisodeHistory(52), EpisodeHistory(53), EpisodeHistory(54), EpisodeHistory(51) }
                    : new[] { EpisodeHistory(51), EpisodeHistory(52), EpisodeHistory(53) },
                "/sync/ratings/movies" => new[] { new { rating = 6, movie = new { ids = new { trakt = 41 } } } },
                "/sync/ratings/episodes" => new[] { EpisodeRating(51, 9), EpisodeRating(52, 7), EpisodeRating(53, 8) },
                "/sync/ratings/seasons" => new[] { new { rating = 7, season = new { ids = new { trakt = 61 } } } },
                "/sync/playback/movies" => new[] { new { type = "movie", movie = new { title = "程序写入续播", ids = new { trakt = 34 } }, progress = 95 } },
                "/sync/playback/episodes" => Array.Empty<object>(),
                "/shows/50/seasons/1/info" => new { number = 1, ids = new { trakt = 61 } },
                "/shows/70" => new { status = "ended" },
                "/shows/70/seasons" => new[]
                {
                    new { number = 1, ids = new { trakt = 72 }, episodes = new[]
                        { new { number = 3, ids = new { trakt = 71 }, first_aired = "2020-01-01T00:00:00Z", episode_type = "season_finale" } } }
                },
                _ => throw new InvalidOperationException(path)
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
            if (path == "/sync/history/movies") response.Headers.Add("X-Pagination-Page-Count", "2");
            return Task.FromResult(response);
        }

        private static object MovieHistory(int id) => new { movie = new { title = $"Film {id}", ids = new { trakt = id } } };
        private static object EpisodeRating(int id, int stars) => new { rating = stars, episode = new { ids = new { trakt = id } } };
        private static object EpisodeHistory(int id) => new
        {
            episode = new { season = 1, number = id - 48, ids = new { trakt = id },
                episode_type = id == 51 ? "season_finale" : "standard" },
            show = new { title = "Trakt show", ids = new { trakt = 50 } }
        };
    }
}
