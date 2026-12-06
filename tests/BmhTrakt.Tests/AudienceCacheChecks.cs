using System.IO;
using BmhTrakt;

internal static class AudienceCacheChecks
{
    private static readonly DateTimeOffset Today = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync(Action<bool, string> check)
    {
        CheckSelection(check);
        var directory = Directory.CreateTempSubdirectory("BmhTrakt-audience-");
        try
        {
            var path = Path.Combine(directory.FullName, "state.sqlite");
            var episode = Episode(1, 1, Today.AddDays(-7));
            var candidate = new AudienceCandidate(episode, "tt0000200", AudiencePriority.CurrentEpisode);
            var target = AudienceTarget.Episode(episode.Imdb)!;
            var clock = new TestClock();
            int reads = 0;
            var loading = new TaskCompletionSource<AudienceScore?>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var store = new LocalStore(path))
            {
                var cache = new AudienceCache(store, clock, (_, _) => { reads++; return loading.Task; }, default);
                cache.Enqueue([candidate, candidate]);
                var warm = cache.DrainAsync();
                using var closed = new CancellationTokenSource();
                var foreground = cache.GetAsync(target, closed.Token);
                var following = cache.GetAsync(target, default);
                closed.Cancel();
                try { await foreground; throw new InvalidOperationException("Window cancellation should stop its wait"); }
                catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
                loading.SetResult(new(8.7m));
                await warm;
                check(await following is { Value: 8.7m } && reads == 1,
                    "background and two windows share one request, and closing a window does not stop the cache write");
            }

            using var reopened = new LocalStore(path);
            var season = SyncRules.SeasonInvitation(Episode(2, 2, Today.AddDays(-1)) with { EpisodeType = "season_finale" })!;
            var restored = new AudienceCache(reopened, clock, (_, _) =>
            {
                reads++;
                return Task.FromException<AudienceScore?>(new IOException("offline fixture"));
            }, default);
            check(restored.ImdbTarget(episode with { Imdb = null }) == target &&
                await restored.GetAsync(target, default) is { Value: 8.7m } && reads == 1,
                "IMDb cached identity and score survive SQLite reopen without a network request");

            clock.Move(TimeSpan.FromHours(24));
            restored.Enqueue([candidate]);
            await restored.DrainAsync();
            restored.Enqueue([candidate]);
            await restored.DrainAsync();
            check(reads == 2 && restored.GetCached(target) is { Score.Value: 8.7m, FetchedAt: var when } && when == Today,
                "expiry triggers a refresh, and failed refresh keeps the old result and throttles background retries");
            clock.Move(TimeSpan.FromMinutes(15));
            restored.Enqueue([candidate]);
            await restored.DrainAsync();
            check(reads == 3, "background retry is allowed again after fifteen minutes");

            restored.RememberImdb(season, "tt0000200");
            var imdbSeason = restored.ImdbTarget(season)!;
            reopened.SaveAudienceScore(imdbSeason, new(null, 0), clock.GetUtcNow());
            var unrated = restored.GetCached(imdbSeason)!;
            check(imdbSeason.IsImdbSeason && imdbSeason != target && unrated.Score.Value is null &&
                unrated.IsFresh(clock.GetUtcNow().AddMinutes(359)) && !unrated.IsFresh(clock.GetUtcNow().AddHours(6)),
                "IMDb season has a distinct persisted identity and a six-hour known-unrated lifetime");

            reopened.SaveDraft(new(season));
            check(restored.DoubanTarget(season) is null, "unmatched Douban seasons have no request target");
            reopened.SaveDraft(new(season, DoubanUrl: "https://movie.douban.com/subject/101/?from=search"));
            var douban = restored.DoubanTarget(season)!;
            reopened.SaveAudienceScore(douban, new(9.1m), clock.GetUtcNow());
            reopened.SaveDraft(new(season, DoubanUrl: "https://movie.douban.com/subject/102/"));
            reopened.Set("imdb:" + episode.Key, "tt0000111");
            check(restored.GetCached(restored.DoubanTarget(season)!) is null &&
                restored.ImdbTarget(episode) == AudienceTarget.Episode("tt0000111"),
                "changing exact site mappings cannot reuse the previous title's score");

            clock.Move(TimeSpan.FromDays(31));
            restored.Enqueue([]);
            check(reopened.GetAudienceScore(target) is null && reopened.GetAudienceImdbId(episode.Key) is null,
                "expired cache values and identifiers are pruned from disk");

            var bounded = new List<AudienceTarget>();
            var limited = new AudienceCache(reopened, clock, (item, _) =>
            {
                bounded.Add(item);
                return Task.FromResult<AudienceScore?>(new(8m));
            }, default);
            var batch = Enumerable.Range(100, 10).Select(id =>
                new AudienceCandidate(Episode(id, id, Today), null, AudiencePriority.CurrentEpisode)).ToArray();
            limited.Enqueue(batch);
            await limited.DrainAsync();
            limited.Enqueue(batch.Take(8));
            await limited.DrainAsync();
            check(bounded.SequenceEqual(batch.Take(8).Select(item => AudienceTarget.Episode(item.Media.Imdb))),
                "background queue takes eight distinct uncached platform targets in priority order");
        }
        finally { directory.Delete(true); }
    }

    private static void CheckSelection(Action<bool, string> check)
    {
        var watched = new WatchedEpisodes("", []);
        var current = Episode(1, 1, Today.AddDays(-7));
        var finale = Episode(2, 2, Today.AddDays(-1)) with { EpisodeType = "season_finale" };
        var future = Episode(3, 3, Today.AddDays(1));
        var draft = Episode(10, 1, Today.AddDays(-20)) with { ShowId = 20 };
        var shows = new Dictionary<int, ShowCatalog> { [50] = new(true, [current, finale, future], "tt0000200") };
        var catalog = new CatalogResult([new(finale, 0), new(current, 60)], shows, []);
        var selection = AudiencePrefetch.Select([draft], [new(current, 40)], catalog, watched, Today);
        check(selection.Select(item => (item.Media.Key, item.Priority)).SequenceEqual(new[]
        {
            (draft.Key, AudiencePriority.NewDraft), (current.Key, AudiencePriority.CurrentEpisode),
            (finale.Key, AudiencePriority.NextEpisode), (SyncRules.SeasonInvitation(finale)!.Key, AudiencePriority.NextEpisode)
        }) && selection[^1].ShowImdb == "tt0000200", "new drafts, changed current episode, aired next episode and finale season are prepared in order");
        check(AudiencePrefetch.Select([], [new(current, 60)], catalog, watched, Today).Count == 0 &&
            AudiencePrefetch.Select([], [], catalog with { Items = [new(finale, 55)] }, watched, Today)
                .All(item => item.Media.Id != future.Id), "unchanged progress and the unaired next episode are skipped");
    }

    private static Media Episode(int id, int number, DateTimeOffset aired) =>
        new(Kind.Episode, id, "Fixture", ShowId: 50, Season: 1, Episode: number,
            Imdb: "tt" + id.ToString("D7"), SeasonId: 501, Aired: aired);

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = Today;
        public override DateTimeOffset GetUtcNow() => now;
        public void Move(TimeSpan delta) => now += delta;
    }
}
