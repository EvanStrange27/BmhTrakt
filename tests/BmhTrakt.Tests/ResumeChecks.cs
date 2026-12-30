using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using BmhTrakt;

internal static class ResumeChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        foreach (var episode in new[] { false, true })
        foreach (double? local in new double?[] { null, 12, 76 })
        {
            string directory = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var path = Path.Combine(directory, "state.sqlite");
                var card = new RecentItem("Title", 2020, episode ? 1 : null, episode ? 2 : null, local ?? 0);
                var source = new Source(card, local.HasValue);
                // Keep these position-only scenarios independent of first-read
                // backfill: the preceding episode is already in older history.
                using var api = new Api(episode) { OlderHistory = episode && local.HasValue };
                using var http = new HttpClient(api);
                using (var store = new LocalStore(path))
                {
                    store.Set("client_id", "test");
                    store.SetSecret("oauth", JsonSerializer.Serialize(new TraktToken("token", "refresh", DateTimeOffset.UtcNow.AddDays(1))));
                    store.SetJson("title:" + card.TitleKey, new Media(episode ? Kind.Episode : Kind.Movie, 10, "Title", 2020));
                    var runner = new SyncRunner(store, source, new(store, http));
                    var preview = await runner.RunAsync(ScanTrigger.Manual, default);
                    check(preview?.ResumeLines?.Count == (api.OlderHistory ? 2 : 1) &&
                        (!api.OlderHistory || preview.ResumeLines.Any(line => line.Contains("第 1 集 · Trakt 已看完"))) &&
                        source.Writes == 0 && api.Uploads == 0, "preview reports old history without writing either service");
                    runner.Live = true;
                    if (local == 12)
                    {
                        // A previously queued (offline) pause must not overwrite the newer cloud position.
                        var media = new Media(episode ? Kind.Episode : Kind.Movie, episode ? 11 : 10, "Title", 2020);
                        store.SaveRound(null, [new(media, 12, false)], DateTimeOffset.UtcNow);
                        await runner.SendPendingAsync(default, acquire: true);
                        check(api.Uploads == 0 && store.Queue().Count == 0, "stale queued progress cannot overwrite the cloud");
                    }
                    var result = await runner.RunAsync(ScanTrigger.Manual, default);
                    check(result?.TraktHealth == SyncHealth.Healthy && source.Writes == (local == 76 ? 0 : 1)
                        && api.Uploads == (local == 76 ? 1 : 0), $"sync {card.Display}, local={local}");
                    check(Math.Abs(api.Progress - (local == 76 ? 76 : 60)) < 0.005 && store.ReadDrafts().Count == 0,
                        "farther position wins without creating ratings");
                    if (episode && local == 76)
                    {
                        var media = new Media(Kind.Episode, 11, "Title", 2020, 10, 1, 1);
                        var queued = new Change(media, 90, false);
                        store.SaveRound([new(media, 76)], [queued], DateTimeOffset.UtcNow);
                        store.SetJson("resume_writes", new Dictionary<string, ResumeWrite> { [media.Key] = new(60, 60) });
                        api.Watched = true;
                        var finished = await runner.RunAsync(ScanTrigger.Manual, default);
                        check(finished!.ResumeLines!.Any(line => line.Contains("Trakt 已看完")) &&
                            source.Writes == 0 && api.Uploads == 1 && store.Queue().Count == 0 &&
                            store.GetJson<List<ListedItem>>("baseline")!.Single().Progress == 100 &&
                            !store.GetJson<Dictionary<string, ResumeWrite>>("resume_writes")!.ContainsKey(media.Key) &&
                            store.FindDraft(media.Key) is { State: "new" } && store.ReadDrafts().Count == 1,
                            "cloud history clears stale pauses, wins over playback, and invites a newly watched episode once");
                        store.SaveRound(null, [queued], DateTimeOffset.UtcNow);
                        await runner.SendPendingAsync(default, acquire: true);
                        check(store.Queue().Count == 0 && api.Uploads == 1, "standalone queue delivery rechecks cloud completion");
                        store.SetAccount("account-one");
                        store.SetAccount("account-two");
                        check(store.Get("cloud_watched_episodes") is null, "cloud completion cache is isolated by account");
                        store.SetAccount("account-one");
                    }
                    store.Set("scan_enabled", "0");
                    store.Set(ScanSchedule.IntervalKey, "35");
                }
                using var reopened = new LocalStore(path);
                var afterRestart = new SyncRunner(reopened, source, new(reopened, http));
                await afterRestart.RunAsync(ScanTrigger.PlaybackExit, default);
                check(source.Writes + api.Uploads == 1 && reopened.Queue().Count == 0 &&
                    reopened.Get("scan_enabled") == "0" && reopened.Get(ScanSchedule.IntervalKey) == "35",
                    "restart preserves timer settings and playback-exit sync is idempotent");
                if (episode && local is null)
                {
                    source.ShowPreviousEpisode();
                    api.PreviousWatched = true;
                    var recovered = await afterRestart.RunAsync(ScanTrigger.Manual, default);
                    check(source.Writes == 2 && recovered?.ResumeLines?.Any(l => l.Contains("已保存")) == true &&
                        api.Uploads == 0, "a completed earlier library episode invalidates a missing next episode's old receipt");
                    await afterRestart.RunAsync(ScanTrigger.Manual, default);
                    check(source.Writes == 2, "the verified next episode is not opened again");
                }
            }
            finally { Directory.Delete(directory, true); }
        }
    }

    private sealed class Source(RecentItem card, bool hasCard) : IRecentSource
    {
        private RecentItem? recent = hasCard ? card : null;
        public void ShowPreviousEpisode() => recent = card with { Episode = 1, Progress = 22 };
        public int Writes { get; private set; }
        public ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false) =>
            new(true, "OK", recent is null ? [] : [recent]);
        public Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger, Func<CancellationToken, Task<string[]>> aliases,
            Func<bool> live, Action opening, uint? input, CancellationToken stop)
        {
            opening();
            Writes++;
            recent = card with { Progress = cloud.Progress - 0.02 };
            return Task.FromResult(new VerifiedResume(recent, false));
        }
    }

    private sealed class Api(bool episode) : HttpMessageHandler
    {
        public bool PreviousWatched;
        public bool OlderHistory;
        public bool Watched;
        public double Progress { get; private set; } = 60;
        public int Uploads { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            var title = new { title = "Title", year = 2020, ids = new { trakt = 10, tmdb = 20 } };
            var ep = new { number = 2, season = 1, ids = new { trakt = 11, tmdb = 22 }, first_aired = "2020-01-01T00:00:00Z", episode_type = "standard" };
            var previous = new { number = 1, season = 1, ids = new { trakt = 9, tmdb = 21 }, first_aired = "2020-01-01T00:00:00Z", episode_type = "standard" };
            object body;
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/sync/last_activities":
                    body = new
                    {
                        movies = new { watched_at = "old", rated_at = "old" },
                        episodes = new { watched_at = Watched || PreviousWatched ? "new" : "old", rated_at = "old" },
                        seasons = new { rated_at = "old" }
                    };
                    break;
                case "/sync/history/episodes":
                    var at = DateTimeOffset.UtcNow.AddHours(-1);
                    body = Watched ? new[] { new { episode = ep, show = title, watched_at = at } } :
                        PreviousWatched || OlderHistory ? new[] { new { episode = previous, show = title,
                            watched_at = PreviousWatched ? at : at.AddDays(-30) } } : Array.Empty<object>();
                    break;
                case "/sync/history/movies":
                case "/sync/ratings/movies":
                case "/sync/ratings/episodes":
                case "/sync/ratings/seasons": body = Array.Empty<object>(); break;
                case "/sync/playback/movies":
                    body = episode ? Array.Empty<object>() : new[] { new { type = "movie", movie = title, progress = Progress } };
                    break;
                case "/sync/playback/episodes":
                    body = episode ? new[] { new { type = "episode", episode = ep, show = title, progress = Progress } } : Array.Empty<object>();
                    break;
                case "/shows/10": body = new { status = "ended miniseries" }; break;
                case "/shows/10/seasons": body = new[] { new { number = 1, episodes = new[] { previous, ep } } }; break;
                case "/scrobble/pause":
                    using (var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop)))
                        Progress = payload.RootElement.GetProperty("progress").GetDouble();
                    Uploads++;
                    body = new { action = "pause" };
                    break;
                default: throw new InvalidOperationException(request.RequestUri.AbsolutePath);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) };
        }
    }
}
