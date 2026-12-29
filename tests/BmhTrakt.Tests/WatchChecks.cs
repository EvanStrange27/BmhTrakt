using System.Net;
using System.Text;
using System.Text.Json;
using BmhTrakt;

internal static class WatchChecks
{
    internal static readonly Media Movie = new(Kind.Movie, 81, "星际穿越", 2014, Imdb: "tt0816692");
    internal static readonly WatchAccounts Accounts = new("local-test", "imdb-a", "douban-a");
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
    internal static WatchSnapshot Empty() => new(Accounts, Now, Now, new(), new(), "revision", new(), new());
    private static WatchTitle Entry(string id, int? score = null) =>
        new(id, "星际穿越 / Interstellar", "entry", true, Now.AddDays(-30), score);
    private static WatchTitle IMDb(Media movie, int? score = null) =>
        new(movie.Imdb!, movie.Title, movie.Kind == Kind.Movie ? "movie" : "episode", true, Now.AddDays(-2), score);
    internal static WatchCatalog Movies()
    {
        var catalog = new WatchCatalog();
        catalog.Titles.Add(Movie.Key, Movie);
        return catalog;
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        check(WatchIndex.Instance.ByDouban["1889243"] == new WatchLink(Movie.Imdb!) &&
            WatchIndex.Instance.ByImdb[new("tt0111161")] == "1292052", "embedded Wikidata index has reciprocal unambiguous IDs");
        var catalog = Movies();
        for (int mask = 1; mask <= 7; mask++)
        {
            var data = Empty();
            if ((mask & 1) != 0) data.Douban.Add("1889243", Entry("1889243"));
            if ((mask & 2) != 0) data.Imdb.Add(Movie.Imdb!, IMDb(Movie));
            if ((mask & 4) != 0) data.Trakt.Add(Movie.Key, new(Movie, Now));
            var row = WatchPlanner.Build(data, catalog, new()).Rows.Single();
            check(row.Tasks.Any(t => t.Site == RatingSite.Douban) == ((mask & 1) == 0) &&
                row.Tasks.Any(t => t.Site == RatingSite.Imdb) == ((mask & 2) == 0) &&
                row.Tasks.Any(t => t.Site == RatingSite.Trakt) == ((mask & 4) == 0) &&
                row.Tasks.All(t => t.Rating is null && t.AddWatch && t.Private == (t.Site == RatingSite.Douban)) &&
                (mask != 1 || row.Tasks.All(t => t.At == Now.AddDays(-30))), $"movie existing-site combination {mask}");
        }

        var j = new WatchJournal { Options = new(Ratings: true) };
        var ratings = Empty();
        ratings.Douban["1889243"] = Entry("1889243", 5);
        WatchRow Plan() => WatchPlanner.Build(ratings, catalog, j).Rows.Single();
        check(Plan().Tasks is [{ Rating: 10 }, { Rating: 10 }], "Douban stars propagate when explicitly enabled");
        ratings.Imdb[Movie.Imdb!] = IMDb(Movie, 9);
        check(Plan().Tasks is [{ Site: RatingSite.Trakt, Rating: 9 }], "use precise compatible ten-star vote");
        ratings.Imdb[Movie.Imdb!] = IMDb(Movie, 6);
        check(Plan().Tasks is [{ Rating: null, AddWatch: true }], "conflicting votes are never propagated");
        ratings.Trakt[Movie.Key] = new(Movie, Now);
        ratings.Ratings[Movie.Key] = 4;
        check(Plan().Tasks.Count == 0, "existing ratings are not overwritten");
        ratings.Douban["1889243"] = Entry("1889243");
        ratings.Imdb[Movie.Imdb!] = IMDb(Movie, 4);
        check(Plan().Tasks is [{ Site: RatingSite.Douban, AddWatch: false, Rating: 2 }], "rating-only action preserves existing watch");
        j.Excluded.Add(Movie.Key);
        check(!Plan().Pending && !Plan().Done, "exclusion wins over pending actions");
        j.Excluded.Clear();
        ratings.Imdb[Movie.Imdb!] = IMDb(Movie) with { Kind = "series" };
        check(WatchPlanner.Build(ratings, catalog, j).Rows.All(r => !r.Pending && r.NeedsMatch), "cross-type conflict stops writes");

        var duplicates = Movies();
        duplicates.Titles.Add("Movie:82", Movie with { Id = 82 });
        var conflict = Empty();
        conflict.Imdb[Movie.Imdb!] = IMDb(Movie);
        check(WatchPlanner.Build(conflict, duplicates, new()).Rows.Single() is { Pending: false, NeedsMatch: true },
            "duplicate IMDb IDs never fan out to two Trakt titles");
        duplicates.Confirmed[Movie.Key] = new(Movie, "1889243");
        check(WatchPlanner.Build(conflict, duplicates, new()).Rows.Single().Key == Movie.Key,
            "one confirmed binding disambiguates a collision");

        Seasons(check);
        EpisodeAlignment(check);
        await Pages(check);
        await Engine(check);
        await Destinations(check);
        WatchCandidateChecks.Run(check);
        WatchDoubanCandidateChecks.Run(check);
        WatchRepairChecks.Run(check);
        await WatchEditionChecks.RunAsync(check);
        await Login(check);
        await Restart(check);
        await CatalogOnly(check);
        await Trakt(check);
        await Mapping(check);
        check(WatchResolver.ParseTrakt("https://app.trakt.tv/shows/friends/seasons/3/episodes/2") == ("friends", 3, 2),
            "specific episode link");
        foreach (var link in new[] { "https://trakt.tv/shows/friends", "https://trakt.tv/movies/a/seasons/1",
            "https://trakt.tv.example/movies/a", "https://x@trakt.tv/movies/a", "http://trakt.tv/movies/a" })
        {
            bool rejected = false;
            try { WatchResolver.ParseTrakt(link); } catch (WatchFailure) { rejected = true; }
            check(rejected, "reject invalid or ambiguous Trakt URL");
        }
    }

    private static void Seasons(Action<bool, string> check)
    {
        const string series = "tt0108778", db = "1393859";
        var m = new Media(Kind.Season, 11, "Friends", 1994, 10, 1);
        var a = new Media(Kind.Episode, 1, "Friends", 1994, 10, 1, 1, "tt1000001", 11, Aired: Now.AddDays(-3));
        var b = a with { Id = 2, Episode = 2, Imdb = "tt1000002", Aired = Now.AddDays(-1) };
        var group = new WatchSeason(m, [a, b], 2);
        var show = new WatchShow(10, m.Title, series, true, [group], Now);
        var data = Empty();
        var cat = new WatchCatalog();
        var journal = new WatchJournal { Options = new(Ratings: true) };
        cat.Shows[10] = show;
        cat.Details[db] = new(db, "老友记 第一季", "series", false, Other: series, Count: 2);
        data.Trakt[a.Key] = new(a, Now);
        WatchRow[] Rows() => WatchPlanner.Build(data, cat, journal).Rows;
        WatchOperation[] Tasks() => Rows().Where(r => r.Pending).SelectMany(r => r.Tasks).ToArray();
        check(Tasks() is [{ Site: RatingSite.Imdb, Media.Id: 1 }], "one episode never marks Douban's season");
        data.Trakt[b.Key] = new(b, Now);
        check(Tasks().Count(t => t.Site == RatingSite.Douban && t.Id == db) == 1, "all Trakt episodes project to one Douban season");
        cat.Details[db] = cat.Details[db] with { Other = a.Imdb };
        check(Tasks().Single(t => t.Site == RatingSite.Douban).ExpectedImdb == a.Imdb,
            "a direct premiere ID with the right season and length identifies a Douban season");
        cat.Details[db] = cat.Details[db] with { Count = 3 };
        check(Tasks().All(t => t.Site != RatingSite.Douban), "premiere ID with wrong episode count is insufficient");
        cat.Details[db] = cat.Details[db] with { Count = 2, Other = b.Imdb };
        check(Tasks().All(t => t.Site != RatingSite.Douban), "a non-premiere episode does not identify a season");
        cat.Details[db] = cat.Details[db] with { Other = series };
        data.Trakt.Clear();
        data.Imdb[a.Imdb!] = IMDb(a);
        check(Tasks() is [{ Site: RatingSite.Trakt, Media.Id: 1 }], "IMDb episode propagates to Trakt");
        data.Imdb[b.Imdb!] = IMDb(b);
        check(Tasks().Count(t => t.Site == RatingSite.Douban) == 1, "all IMDb episodes project to one Douban season");
        data.Imdb.Clear();
        data.Douban[db] = Entry(db, 5);
        check(Tasks().Length == 4 && Tasks().All(t => t.Media.Kind == Kind.Episode && t.Rating is null),
            "a season expands to watches, never episode ratings");
        var selection = WatchPlanner.Build(data, cat, journal);
        var chosen = selection.IncludeEpisodes([selection.Rows.Single(r => r.Key == m.Key), selection.Rows.Single(r => r.Key == b.Key)]);
        check(chosen.Length == 3 && chosen.Sum(row => row.Tasks.Count) == 4,
            "selecting a season includes missing episodes without duplicating individually selected rows");
        check(chosen.Count(row => WatchController.InScope(row, "douban", "episode")) == 2 &&
            chosen.All(row => !WatchController.InScope(row, "imdb", "all")),
            "source filter retains episodes expanded from Douban and respects media type");
        journal.Excluded.Add(m.Key);
        check(Tasks().Length == 0, "exclude the season to exclude its inferred watches");
        journal.Excluded.Clear();
        cat.Shows[10] = show with { Ended = false };
        check(Tasks().Length == 0, "an ongoing show needs a confirmed finale");
        cat.Shows[10] = show with { Seasons = [group with { Episodes = [a, b with { Aired = Now.AddDays(3) }] }] };
        check(Tasks().Length == 0, "future episodes block a season import");
        cat.Shows[10] = show with { Seasons = [group with { Episodes = [a, a] }] };
        check(Tasks().Length == 0, "duplicate or incomplete episode catalog blocks a season import");
        cat.Shows[10] = show;
        cat.Details[db] = cat.Details[db] with { Count = 3 };
        check(Tasks().Length == 0 && Rows().Single().NeedsMatch, "mismatched season lengths need attention");
        data.Douban.Clear();
        data.Imdb[series] = new(series, "Friends", "series", true, Now);
        check(Rows().Single() is { NeedsMatch: true, Pending: false }, "an IMDb series alone never expands");
        cat.Confirmed[m.Key] = new(m, null, series);
        check(Tasks().Length == 4 && Tasks().All(t => t.Media.Season == 1), "only the selected season expands");
        check(Rows().Single(r => r.Key == "I:" + series) is { Group: true, NeedsMatch: false, Done: false },
            "the original series stays available to select further seasons");
        journal.Excluded.Add("I:" + series);
        check(Tasks().Length == 0, "exclude the entire series to stop all derived seasons");
    }

    private static void EpisodeAlignment(Action<bool, string> check)
    {
        const string series = "tt0108778";
        var m = new Media(Kind.Season, 111, "Example", 1994, 10, 2);
        var firstDate = DateTimeOffset.Parse("1994-10-02T00:00:00Z");
        var eps = Enumerable.Range(1, 4).Select(n => new Media(Kind.Episode, 300+n, "Example", 1994, 10, 2, n,
            SeasonId: 111, Aired: firstDate.AddDays(7*n))).ToArray();
        var group = new WatchSeason(m, eps, eps.Length);
        var show = new WatchShow(10, "Example", series, true, [group], Now);
        var ext = eps.Select(e => new ExternalEpisode($"tt1000{e.Id}", 2, e.Episode, DateOnly.FromDateTime(e.Aired!.Value.UtcDateTime))).ToArray();
        var shifted = ext.Select(e => e with { Season = 1, Episode = e.Episode + 28 }).ToArray();
        var exact = WatchEpisodeLinks.Match(show, ext);
        check(exact.Count == 4 && exact.Values.All(t => !t.BySequence), "identical seasons and unique dates align");
        var split = WatchEpisodeLinks.Match(show, shifted);
        check(split.Count == 4 && split.Values.All(t => t.BySequence), "different numbering requires a verified sequence and manual review");
        check(WatchEpisodeLinks.Match(show, shifted.Take(2).ToArray()).Count == 0,
            "one or two coincident dates cannot establish a sequence");
        check(WatchEpisodeLinks.Match(show, [.. shifted, new("tt1999999", 1, 88, ext[1].Date)]).Count == 0,
            "two IMDb entries airing together cannot serve as anchors");
        var sameDay = eps.Select(e => e.Episode == 3 ? e with { Aired = eps[1].Aired } : e).ToArray();
        check(WatchEpisodeLinks.Match(show with { Seasons = [group with { Episodes = sameDay }] }, shifted).Count == 0,
            "same-day Trakt episodes do not collapse into one IMDb watch");
        var conflict = eps.Select(e => e.Episode == 3 ? e with { Imdb = ext[1].Id } : e).ToArray();
        check(WatchEpisodeLinks.Match(show with { Seasons = [group with { Episodes = conflict }] }, shifted).Count == 0,
            "known conflicting episode IDs overrule date-derived positions");
        var snapshot = Empty();
        foreach (var episode in eps) snapshot.Trakt[episode.Key] = new(episode, Now, series);
        var catalog = new WatchCatalog();
        catalog.Shows[show.Id] = show;
        catalog.EpisodeIds[series] = new(Now, shifted);
        var j = new WatchJournal { Options = new(Automatic: true) };
        var view = WatchPlanner.Build(snapshot, catalog, j);
        check(view.Rows.Count(row => WatchController.Matches(row,"review")) == 4 &&
            WatchEngine.Select(view, null, true).Length == 0, "a newly observed differently numbered series cannot silently sync");
        var one = view.Rows.First(r=>r.Review).Tasks.Single();
        var review = WatchPlan.Build(view, RatingSite.Imdb, "review", null);
        check(review.Tasks.Length == 4 && WatchPlan.Build(view, RatingSite.Imdb, "pending", null).Tasks.Length == 0 &&
            WatchPlan.Build(view, RatingSite.Douban, "review", null).Tasks.Length == 0,
            "a plan isolates inferred links by scope and target");
        check(WatchEngine.Select(view, [one.Key], false) is [{ Site: RatingSite.Imdb, Link.BySequence: true }],
            "only the reviewed target is accepted");
        check(WatchPlan.Build(view, RatingSite.Imdb, "review", null).Digest != review.Digest &&
            WatchPlan.Build(view, RatingSite.Imdb, "queued", null).Tasks.Single() == one,
            "explicit confirmation moves only one link to the queue and invalidates the old plan");
        catalog.EpisodeIds[series] = new(Now.AddDays(-15), shifted);
        check(WatchPlanner.Build(snapshot, catalog, j).Rows.All(row => !row.Pending), "stale proposals expire");
        catalog.EpisodeIds[series] = new(Now, shifted);
        snapshot.Trakt.Clear();
        catalog.Details["1393859"] = new("1393859", "示例 第二季", "series", false, Other: series, Count: 4);
        foreach (var ep in shifted)
            snapshot.Imdb[ep.Id] = new(ep.Id,"Episode","episode",true, Now, Parent:series, Season:ep.Season, Episode:ep.Episode);
        view = WatchPlanner.Build(snapshot, catalog, j);
        check(view.Rows.Count(r => r.Review) == 5 && WatchEngine.Select(view, null, true).Length == 0,
            "the inferred reverse direction also requires review for episodes and the corresponding Douban season");
        catalog.EpisodeIds[series] = new(Now, ext);
        snapshot.Imdb.Clear();
        foreach (var episode in eps) snapshot.Trakt[episode.Key] = new(episode, Now, "tt9999999");
        check(WatchPlanner.Build(snapshot, catalog, j).Rows.All(row => row.Tasks.All(t => t.Site != RatingSite.Imdb)),
            "mismatched parent series never uses fallback identifiers");
    }

    private static async Task Pages(Action<bool, string> check)
    {
        var a = Entry("10");
        var b = Entry("20");
        var pages = new Queue<WatchPage>([new("acct", 2, [a], "next"), new("acct", 2, [b], null)]);
        var result = await WatchService.CollectAsync(RatingSite.Douban, null, (_, _) => Task.FromResult(pages.Dequeue()), _ => { });
        check(result.Items.Count == 2 && pages.Count == 0, "page traversal");
        foreach (var last in new[] { new WatchPage("other", 2, [b], null), new("acct", 2, [a], null),
            new("acct", 2, [], null), new("acct", 2, [b], "next"), new("acct", 3, [b], null),
            new("acct", 2, [b with { Rating = 7 }], null) })
        {
            bool failed = false;
            try
            {
                await WatchService.CollectAsync(RatingSite.Douban, null, (cursor, _) =>
                    Task.FromResult(cursor is null ? new("acct", 2, [a], "next") : last), _ => { });
            }
            catch (WatchFailure) { failed = true; }
            check(failed, "bad pages never turn into an empty watch history");
        }
        var prior = new WatchList("acct", Enumerable.Range(1, 22).Select(n => Entry(n.ToString())).ToDictionary(x => x.Id));
        int calls = 0;
        var delta = await WatchService.CollectAsync(RatingSite.Douban, prior, (_, _) =>
        {
            calls++;
            return Task.FromResult(new WatchPage("acct", 23, [Entry("100"), .. prior.Items.Values.Take(14)], "next"));
        }, _ => { });
        check(calls == 1 && delta.Items.Count == 23 && delta.Items.ContainsKey("100"), "incremental prefix reuses a consistent tail");
    }

    private static async Task Engine(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-book-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.SetAccount(Accounts.Trakt);
            var mock = new Session();
            var live = true;
            var engine = new WatchEngine(store, () => live, _ => mock);
            var db = engine.Storage;
            db.Save(Accounts, Movies());
            mock.Data.Douban["1889243"] = Entry("1889243");
            Task<WatchView> Run(bool auto = false, HashSet<string>? approved = null) =>
                engine.RunAsync(auto, approved, false, _ => { }, default);
            var preview = await Run();
            var keys = preview.Rows.Single().Tasks.Select(t => t.Key).ToHashSet();
            check(keys.Count == 2 && mock.Writes.Count == 0 && db.Load()!.Rows.Single().Pending,
                "first scan and re-opening preview never write");
            mock.Fail = RatingSite.Imdb;
            var partial = await Run(approved: keys);
            check(mock.Writes.Count == 2 && partial.Rows.Single().Failure is not null &&
                db.Load()!.Journal.Approved.Count == 1, "partial success checkpoints only the remaining site");
            mock.Fail = null;
            mock.StopReading = true;
            mock.TargetChecks.Clear();
            var resumed = await Run(approved: db.Load()!.Journal.Approved);
            check(mock.Writes.Count == 3 && mock.Writes.Last().Site == RatingSite.Imdb && resumed.Rows.Single().Done &&
                mock.HistoryReads == 1 && mock.TargetChecks is [RatingSite.Imdb] && resumed.Snapshot.At == preview.Snapshot.At,
                "resume checks only the missing destination even when the source is unavailable");
            await Run(approved: keys);
            check(mock.Writes.Count == 3 && mock.TargetChecks.Count == 1, "a stale confirmation makes no network calls");
            mock.StopReading = false;
            mock.Data = Empty();
            mock.Data.Imdb[Movie.Imdb!] = IMDb(Movie);
            var baseline = await Run();
            engine.Configure(baseline, new(Automatic: true));
            await Run(auto: true);
            check(mock.Writes.Count == 3, "opting in does not auto-import the existing archive");
            mock.Data.Trakt["Movie:9"] = new(new(Kind.Movie, 9, "Movie", Imdb: "tt0111161"), Now);
            await Run(auto: true);
            check(mock.Writes.Count == 5 && mock.Writes.Skip(3).All(o => o.Media.Id == 9),
                "one newly watched movie creates two writes");
            await Run(auto: true);
            check(mock.Writes.Count == 5, "receipt reads do not feed back");
            mock.Data.Douban.Remove("1292052");
            await Run(auto: true);
            check(mock.Writes.Count == 5, "manual unwatch is not reversed automatically");
            live = false;
            bool blocked = false;
            try { await Run(approved: keys); } catch (WatchFailure) { blocked = true; }
            check(blocked && mock.Writes.Count == 5, "global preview mode prevents every watch write");
            live = true;
            mock.Data = Empty();
            mock.Data.Douban["1889243"] = Entry("1889243");
            var exact = (await Run()).Rows.Single().Tasks.Single(t => t.Site == RatingSite.Imdb);
            mock.Data = mock.Data with { Accounts = Accounts with { Imdb = "other" } };
            blocked = false;
            try { await Run(approved: [exact.Key]); } catch (WatchFailure) { blocked = true; }
            check(blocked && db.Profile is null && mock.Writes.Count == 5, "account change invalidates approval");
            var other = await Run();
            check(!other.Journal.Options.Automatic && other.Journal.Approved.Count == 0, "new identity has no inherited consent");
            db.Clear();
            check(db.Load() is null, "clear removes local profile without remote operations");
            var at = DateTimeOffset.UtcNow;
            store.RememberImportedWatch(Accounts.Trakt, Movie, at);
            var history = new RatingHistory("one", "two", new() { [Movie.Key] = at });
            check(store.ImportRatingHistory(history, null, [Movie], null) == 0, "an imported watch is quiet");
            history.WatchedAt![Movie.Key] = at.AddHours(1);
            check(store.ImportRatingHistory(history, null, [Movie], null) == 1, "later rewatch is independent");
        }
        finally { dir.Delete(true); }
    }

    private static async Task Destinations(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-target-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.SetAccount(Accounts.Trakt);
            var mock = new Session { StopReading = true };
            var engine = new WatchEngine(store, () => true, _ => mock);
            var db = engine.Storage;
            const string series = "tt0108778";
            var season = new Media(Kind.Season, 91, "Sample", 2000, 89, 2);
            var eps = Enumerable.Range(1, 25).Select(n => new Media(Kind.Episode, 100+n, "Sample",
                2000, 89, 2, n, SeasonId: 91, Aired: Now.AddDays(n*7-500))).ToArray();
            var catalog = new WatchCatalog();
            catalog.Shows[89] = new(89, "Sample", series, true, [new(season, eps, 25)], Now);
            catalog.EpisodeIds[series] = new(Now, eps.Select(e => new ExternalEpisode($"tt2000{e.Id}", 1,
                e.Episode+8, DateOnly.FromDateTime(e.Aired!.Value.UtcDateTime))).ToArray());
            foreach (var episode in eps) mock.Data.Trakt[episode.Key] = new(episode, Now, series);
            db.Save(mock.Data);
            db.Save(Accounts, catalog);
            db.Activate(Accounts);
            var plan = WatchPlan.Build(db.Load()!, RatingSite.Imdb, "review", null);
            check(plan.Tasks.Length == eps.Length &&
                WatchPlan.Build(db.Load()!, RatingSite.Imdb, "review", eps[0].Key).Tasks.Length == 1,
                "selection is deterministic and can be restricted to one row");
            mock.OnVerify = () => throw new WatchFailure("需登录", code: "login");
            var blocked = await engine.RunAsync(false, plan.Tasks.Select(t => t.Key).ToHashSet(), true, _ => { }, default);
            check(mock.Writes.Count == 0 && blocked.Journal.Interruptions["imdb"] == "login" && blocked.Rows.Count(r => r.Deferred) == 24 &&
                blocked.Rows.Count(r => r.Failed) == 1 && db.Load()!.Journal.Approved.Count == 25,
                "a failed identity check pauses only the targeted service and keeps every approval");
            mock.OnVerify = null;
            mock.TargetChecks.Clear();
            mock.Data = mock.Data with { Accounts = Accounts with { Douban = "offline" } };
            var batchStarts = new List<int>();
            mock.Batch = async tasks =>
            {
                batchStarts.Add(mock.Writes.Count);
                if (mock.Writes.Count == 0) throw new WatchFailure("retired ID", code: "batch_item");
                check(tasks.Length <= 10 && tasks.All(t => t.Rating is null && t.Site == RatingSite.Imdb),
                    "only small IMDb watch-only batches are submitted");
                if (mock.Writes.Count == 20)
                {
                    var checkpoint = db.Load()!;
                    check(checkpoint.Snapshot.Imdb.Count == 20 && checkpoint.Journal.Approved.Count == 5,
                        "durable progress commits receipts with the remaining approvals");
                    throw new WatchFailure("batch unsupported", code: "batch");
                }
                return await Task.WhenAll(tasks.Select(mock.WriteAsync));
            };
            var complete = await engine.RunAsync(false, db.Load()!.Journal.Approved, true, _ => { }, default);
            check(batchStarts.SequenceEqual([0, 10, 20]), "an item-specific failure falls back for one batch only");
            check(mock.Writes.Count == 25 && mock.HistoryReads == 0 && mock.TargetChecks is [RatingSite.Imdb] &&
                !complete.Rows.Any(r => r.Pending) && complete.Rows.Count(r => r.Done) == 25 &&
                db.Load()!.Snapshot.Imdb.Values.All(i => i.Parent == series && i.Season == 1) &&
                complete.Journal.Approved.Count == 0 && complete.Journal.Errors.Count == 0 && complete.Journal.Interruptions.Count == 0,
                "resume keeps the verified numbering, falls back safely and never checks another account");
        }
        finally { dir.Delete(true); }
    }

    private static async Task Login(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-login-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.SetAccount(Accounts.Trakt);
            using var http = new HttpClient();
            var trakt = new TraktClient(store, http);
            var runner = new SyncRunner(store, new RecentReader(() => null), trakt) { Live = true };
            var mock = new Session { StopReading = true };
            WatchController Create() => new(store, runner, trakt, _ => throw new Exception(), default, _ => mock);
            var db = new WatchStorage(store);
            var sync = Create();
            await sync.SignInAsync(RatingSite.Douban, () => Task.CompletedTask);
            check(mock.Verifications.Count == 0 && !sync.CanRestore, "first login does not look up an absent preview");
            var snapshot = Empty();
            snapshot.Douban["1889243"] = Entry("1889243", 5);
            var catalog = Movies();
            catalog.Confirmed[Movie.Key] = new(Movie, "1889243");
            var saved = new WatchJournal
            {
                Options = new(Ratings: true, Private: false, Automatic: true, Minutes: 37),
                NextRun = Now, CatalogWarning = "previous warning",
                PriorSignals = ["D:1889243"], Removed = ["I:tt0111161"], Excluded = ["T:Movie:8"]
            };
            var op = WatchPlanner.Build(snapshot, catalog, saved).Rows.Single().Tasks.First();
            saved.Approved.Add(op.Key);
            saved.AfterWatch[op.Key] = op.RatingOnlyKey!;
            saved.Errors[op.Key] = "waiting";
            saved.Log("test", "saved");
            db.Save(snapshot);
            db.Save(Accounts, catalog);
            db.Save(Accounts, saved);
            db.Activate(Accounts);
            sync = Create();
            var original = sync.View;
            foreach (var site in new[] { RatingSite.Douban, RatingSite.Imdb, RatingSite.Trakt })
            {
                await sync.SignInAsync(site, () =>
                {
                    sync.CheckDue();
                    sync.Start(requested: [op.Key]);
                    sync.Clear();
                    check(sync.Busy && sync.SigningIn && !sync.Writing && sync.View is null &&
                        !sync.Items(null).Any() && db.Profile is null && db.WasActive(Accounts),
                        $"{site} sign-in hides private records and blocks sync and clear until identity is known");
                    return Task.CompletedTask;
                });
                check(ReferenceEquals(original, sync.View) && sync.View is not null && !sync.Busy && sync.Error is null &&
                    mock.Verifications.Last() == (Accounts, site) && db.Profile == Accounts &&
                    JsonSerializer.Serialize(db.Load()!.Journal) == JsonSerializer.Serialize(saved),
                    $"{site} reauthentication preserves the complete journal and cached preview");
            }
            bool canceled = false;
            try { await sync.SignInAsync(RatingSite.Douban, () => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { canceled = true; }
            check(canceled && sync.View?.Snapshot.At == Now && db.Profile == Accounts,
                "closing the sign-in window still rechecks the original identity");

            mock.IdentityError = new WatchFailure("limited");
            await sync.SignInAsync(RatingSite.Douban, () => Task.CompletedTask);
            check(sync.View is null && sync.CanRestore && sync.Error == "limited" && !sync.Busy &&
                db.Profile is null && db.WasActive(Accounts) && db.Snapshot(Accounts)?.FullAt == Now,
                "unverified identity keeps the saved account offline and retryable");
            mock.IdentityError = null;
            sync = Create();
            sync.Restore();
            await sync.WaitAsync();
            check(mock.Verifications.Last() == (null, null) && sync.View is { Journal.Paused: false } &&
                sync.View.Catalog.Confirmed[Movie.Key].Douban == "1889243" &&
                JsonSerializer.Serialize(sync.View.Journal) == JsonSerializer.Serialize(saved),
                "after restart all three IDs must verify before restoring the same account and its existing schedule");

            var other = Accounts with { Douban = "other" };
            mock.Data = Empty() with { Accounts = other };
            await sync.SignInAsync(RatingSite.Douban, () => Task.CompletedTask);
            check(sync.View is null && !sync.CanRestore && !sync.Items(null).Any() &&
                db.Profile is null && db.Snapshot(Accounts) is not null && db.Snapshot(other) is null,
                "a different Douban user cannot see or replace the old user's records");
            db.Save(mock.Data with { At = Now.AddDays(1) });
            db.Save(other, new WatchJournal { Options = new(Automatic: true) });
            await sync.SignInAsync(RatingSite.Douban, () => Task.CompletedTask);
            check(sync.View is { Rows.Length: 0, Journal.Paused: true } && sync.View.Snapshot.Accounts == other &&
                sync.View.Journal.Approved.Count == 0 && sync.View.Catalog.Confirmed.Count == 0,
                "an existing second account restores only its own data and cannot resume old writes unattended");

            // v1.5.2 discarded the active pointer. The newest saved snapshot
            // belongs to someone else. Only the matching profile can be restored.
            db.Detach();
            mock.Data = Empty();
            sync = Create();
            sync.Restore();
            await sync.WaitAsync();
            check(sync.View?.Snapshot.At == Now && sync.View.Journal.Approved.SetEquals([op.Key]) &&
                sync.View.Journal.Paused && sync.View.Journal.Options == saved.Options && db.Profile == Accounts,
                "legacy recovery uses verified owners and retains the original queue, observation time and settings");
            int calls = mock.Verifications.Count;
            sync.Restore();
            check(calls == mock.Verifications.Count && !sync.Busy, "recovery of an active preview is idempotent");
            sync.Clear();
            sync = Create();
            sync.Restore();
            await sync.WaitAsync();
            check(sync.View is null && db.Snapshot(Accounts) is null && db.Snapshot(other) is not null &&
                db.Profile is null && mock.Writes.Count == 0 && mock.HistoryReads == 0 && mock.EpisodeQueries == 0,
                "explicitly cleared data stays cleared, with no history scans, directory lookups or writes during any login");
        }
        finally { dir.Delete(true); }
    }

    private static async Task Restart(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-queue-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.SetAccount(Accounts.Trakt);
            var mock = new Session();
            var engine = new WatchEngine(store, () => true, _ => mock);
            var db = engine.Storage;
            db.Save(Accounts, Movies());
            var source = Entry("1889243", 5);
            mock.Data.Douban[source.Id] = source;
            Task<WatchView> Run(HashSet<string>? approved = null) =>
                engine.RunAsync(false, approved, false, _ => { }, default);
            var view = engine.Configure(await Run(), new(Ratings: true, Automatic: true));
            var paused = engine.Update(view, (j, _) => j.Paused = true);
            var resumed = engine.Configure(paused, paused.Journal.Options);
            check(!db.Load()!.Journal.Paused && resumed.Journal.Options.Automatic, "re-enabling a paused schedule resumes it");
            var task = resumed.Rows.Single().Tasks.Single(t => t.Site == RatingSite.Trakt);
            using var pause = new CancellationTokenSource();
            mock.OnVerify = pause.Cancel;
            bool cancelled = false;
            try { await engine.RunAsync(false, [task.Key], true, _ => { }, pause.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            check(cancelled && db.Load()!.Journal.Approved.SetEquals([task.Key]) && mock.Writes.Count == 0,
                "pause during preflight keeps exactly the approved operation");
            mock.OnVerify = null;
            mock.Data.Douban[source.Id] = source with { At = Now };
            await Run();
            await Run([task.Key]);
            check(db.Load()!.Journal.Approved.Count == 0 && mock.Writes.Count == 0,
                "Trakt import approval expires when the source date changed");
            mock.Data.Douban[source.Id] = source;
            var original = await Run();
            mock.Fail = RatingSite.Trakt;
            await Run([task.Key]);
            mock.Fail = null;
            mock.Data.Trakt[Movie.Key] = new(Movie, task.At);
            var retry = await Run();
            check(retry.Journal.Approved.SetEquals([task.RatingOnlyKey!]) && retry.Rows.Single().Failure is not null,
                "if only a watch succeeded the remaining rating can be retried");
            await Run(retry.Journal.Approved);
            check(mock.Writes.Last() is { Site: RatingSite.Trakt, Rating: 10, AddWatch: false } &&
                db.Load()!.Journal.Approved.Count == 0, "resuming a partial vote never adds a duplicate watch");
            var excluded = engine.Update(await Run(), (j, _) =>
                j.Excluded.UnionWith(original.Rows.Single().Identities()));
            check(excluded.Rows.Single().Excluded && excluded.Journal.Excluded.Contains("D:" + source.Id) &&
                excluded.Journal.Excluded.Contains("I:" + Movie.Imdb), "exclusions persist across identity changes");
            var preflight = await engine.RunAsync(false, null, true, _ => { }, default, checkpoint =>
                check(checkpoint.Snapshot.Douban.Count == 1 && checkpoint.Rows.Single().Excluded,
                      "a complete snapshot is visible before enrichment finishes"));
            check(preflight.Rows.Single().Excluded && mock.Writes.Count == 2, "enrichment cannot write approved tasks");
        }
        finally { dir.Delete(true); }
    }

    private static async Task CatalogOnly(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-catalog-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.SetAccount(Accounts.Trakt);
            var mock = new Session();
            var engine = new WatchEngine(store, () => true, _ => mock);
            var db = engine.Storage;
            var baseline = await engine.RunAsync(false, null, false, _ => { }, default);
            engine.Configure(baseline, new(Automatic: true));
            mock.Data.Trakt[Movie.Key] = new(Movie, Now);
            mock.Data.Douban["9876543210"] = Entry("9876543210");
            mock.DetailError = new WatchFailure("豆瓣 · 访问受限。");
            var limited = await engine.RunAsync(true, null, true, _ => { }, default);
            check(limited.Journal.CatalogWarning is not null && limited.Journal.Approved.Count == 1 &&
                mock.Writes is [{ Site: RatingSite.Imdb }], "optional metadata outage blocks delivery only to the unavailable service");
            mock.DetailError = null;
            mock.Data.Douban.Clear();
            var retry = await engine.RunAsync(true, null, true, _ => { }, default);
            check(retry.Journal.CatalogWarning is null && retry.Journal.Approved.Count == 0 &&
                mock.Writes is [{ Site: RatingSite.Imdb }, { Site: RatingSite.Douban }],
                "recovered services process only the missed action");
            var m = new Media(Kind.Season, 11, "A", 1994, 10, 1);
            var ep = new Media(Kind.Episode, 1, "A", 1994, 10, 1, 1, Aired: Now);
            var snapshot = Empty();
            snapshot.Trakt[ep.Key] = new(ep, Now, "tt1111111");
            db.Save(snapshot);
            var cat = new WatchCatalog();
            cat.Shows[10] = new(10, "A", "tt1111111", true, [new(m,[ep],1)],Now);
            db.Save(Accounts, cat);
            mock.StopReading = true;
            mock.DetailError = new WatchFailure("No other service reads allowed");
            mock.Episodes = [new("tt1101111",1,1,DateOnly.FromDateTime(Now.UtcDateTime))];
            var updated = await engine.ResolveEpisodesAsync(_ => { }, default);
            check(updated.Rows.Single(r => r.Key == ep.Key).ImdbId == "tt1101111" &&
                updated.Snapshot.At == snapshot.At && db.Load()!.Snapshot.FullAt == snapshot.FullAt &&
                mock.Writes.Count == 2 && mock.EpisodeQueries == 1 &&
                updated.Journal.PriorSignals.SetEquals(retry.Journal.PriorSignals),
                "catalog-only scan preserves history, schedule baseline and consent without reading the three libraries");
            await engine.ResolveEpisodesAsync(_ => { }, default);
            check(mock.EpisodeQueries == 1, "recent episode metadata is reused");
        }
        finally { dir.Delete(true); }
    }

    private static async Task Mapping(Action<bool, string> check)
    {
        var mock = new Session();
        var catalog = new WatchCatalog();
        var snapshot = mock.Data;
        snapshot.Douban["1889243"] = Entry("1889243");
        var resolver = new WatchResolver(mock, snapshot, catalog, WatchIndex.Instance);
        var missing = WatchPlanner.Build(snapshot, catalog, new()).Rows.Single();
        check(missing.NeedsMatch && missing.Tasks.Count == 0, "an unknown target is never selected by title");
        await resolver.EnrichAsync(_ => { }, () => { }, default);
        var row = WatchPlanner.Build(snapshot, catalog, new()).Rows.Single();
        check(row.Key == Movie.Key && row.Tasks.Count == 2, "Wikidata plus exact Trakt ID lookup matches a movie");
        var match = await resolver.MatchAsync(missing, new("https://trakt.tv/movies/interstellar-2014", Movie.Imdb!, "1889243"));
        check(match.Link.Media == Movie && match.Link.Douban == "1889243", "manual official links are read back");
        var failed = false;
        try { await resolver.MatchAsync(missing, new("https://trakt.tv/movies/interstellar-2014", Movie.Imdb!, "1234")); }
        catch (WatchFailure) { failed = true; }
        check(failed, "a different Douban ID cannot replace the source in the dialog");
        failed = false;
        try { await resolver.MatchAsync(missing, new("https://trakt.tv/movies/interstellar-2014", "tt0111161", "1889243")); }
        catch (WatchFailure) { failed = true; }
        check(failed, "a different IMDb title cannot silently replace a verified Trakt ID");
        var series = new WatchTitle("tt1000000", "Series", "series", false);
        var subject = new WatchTitle("503", "系列 第二季", "series", true, Count: 10, Other: "tt1000001");
        var season = new Media(Kind.Season, 222, series.Title, 2024, 111, 2);
        var premiere = new Media(Kind.Episode, 333, series.Title, 2024, 111, 2, 1, subject.Other);
        var seasonSource = new Session
        {
            Show = new(111, series.Title, series.Id, true, [new(season, [premiere], 10)], Now),
            Details = { [series.Id] = series, [subject.Id] = subject }
        };
        seasonSource.Data.Douban[subject.Id] = subject;
        var catalogWithSeason = new WatchCatalog { Details = { [subject.Id] = subject } };
        var origin = WatchPlanner.Build(seasonSource.Data, catalogWithSeason, new()).Rows.Single();
        var seasonResolver = new WatchResolver(seasonSource, seasonSource.Data, catalogWithSeason, new());
        var selection = await seasonResolver.MatchAsync(origin, new("https://trakt.tv/shows/111/seasons/2", subject.Other!, subject.Id));
        check(selection.Link.Media == season && selection.Link.Douban == subject.Id && selection.Summary.Contains(series.Title) &&
            catalogWithSeason.Confirmed.Count == 0, "an exact premiere hint resolves to the verified parent series for manual review");
        mock.LookupError = new HttpRequestException("error", null, HttpStatusCode.TooManyRequests);
        var outage = new WatchResolver(mock, snapshot, new(), WatchIndex.Instance);
        await outage.EnrichAsync(_ => { }, () => { }, default);
        check(outage.Warning?.Contains("Trakt") == true, "access limits preserve the list and identify the service");
    }

    internal sealed class Session : IWatchSession
    {
        public WatchSnapshot Data = Empty();
        public List<WatchOperation> Writes = [];
        public RatingSite? Fail;
        public bool StopReading;
        public int HistoryReads;
        public Exception? LookupError;
        public WatchShow? Show;
        public Dictionary<string, WatchTitle> Details { get; } = new();
        public Exception? DetailError;
        public ExternalEpisode[] Episodes = [];
        public int EpisodeQueries;
        public Exception? IdentityError;
        public List<(WatchAccounts? Previous, RatingSite? Site)> Verifications = [];
        public void Dispose() { }
        private WatchAccounts? bound;
        public List<RatingSite> TargetChecks = [];
        public Action? OnVerify;
        public Func<WatchOperation[], Task<WatchReceipt[]>>? Batch;
        public Task<WatchReceipt[]> WriteWatchesAsync(WatchOperation[] tasks) =>
            Batch?.Invoke(tasks) ?? throw new WatchFailure("batch unavailable", code: "batch");
        public void Bind(WatchAccounts profile) => bound = profile;
        public Task VerifyTargetAsync(RatingSite site)
        {
            TargetChecks.Add(site);
            OnVerify?.Invoke();
            if (bound is null || (site switch
            {
                RatingSite.Imdb => bound.Imdb != Data.Accounts.Imdb,
                RatingSite.Trakt => bound.Trakt != Data.Accounts.Trakt,
                _ => bound.Douban != Data.Accounts.Douban
            })) throw new WatchFailure("账号不符", code: "account");
            return Task.CompletedTask;
        }
        public Task<WatchAccounts> IdentifyAsync(WatchAccounts? previous, RatingSite? changed)
        {
            Verifications.Add((previous, changed));
            return IdentityError is null ? Task.FromResult(Data.Accounts) : throw IdentityError;
        }
        public Task<WatchSnapshot> ScanAsync(WatchSnapshot? prior, bool ratings)
        {
            HistoryReads++;
            if (StopReading) throw new OperationCanceledException();
            return Task.FromResult(JsonSerializer.Deserialize<WatchSnapshot>(JsonSerializer.Serialize(Data))!);
        }
        public Task<WatchLookup?> LookupAsync(string imdb) => LookupError is null ?
            Task.FromResult<WatchLookup?>(imdb == Movie.Imdb ? new(Movie) : null) : throw LookupError;
        public Task<Media> MovieAsync(string slug) => Task.FromResult(Movie);
        public Task<WatchShow> ShowAsync(string slug) => Task.FromResult(Show ?? throw new InvalidOperationException());
        public Task<WatchTitle?> DetailAsync(RatingSite site, string id) => DetailError is null ?
            Task.FromResult<WatchTitle?>(Details.GetValueOrDefault(id) ?? (site == RatingSite.Imdb ?
                IMDb(Movie) : Entry(id) with { Kind = "movie", Other = Movie.Imdb })) : throw DetailError;
        public Task<WatchTitle?> SearchAsync(string imdb) => Task.FromResult<WatchTitle?>(null);
        public Task<ExternalEpisode[]> EpisodesAsync(string imdb)
        {
            EpisodeQueries++;
            return Task.FromResult(Episodes);
        }
        public Task<WatchReceipt> WriteAsync(WatchOperation op)
        {
            Writes.Add(op);
            if (Fail == op.Site) throw new WatchFailure("test failure", false);
            if (op.Site == RatingSite.Trakt)
            {
                if (op.AddWatch) Data.Trakt[op.Media.Key] = new(op.Media, op.At);
                if (op.Rating is int rating) Data.Ratings[op.Media.Key] = rating;
            }
            if (op.Site == RatingSite.Imdb) Data.Imdb[op.Id] = IMDb(op.Media, op.Rating);
            if (op.Site == RatingSite.Douban) Data.Douban[op.Id] = Entry(op.Id, op.Rating);
            return Task.FromResult(new WatchReceipt(op.Id, true, op.Rating));
        }
    }

    private static async Task Trakt(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("watch-api-");
        try
        {
            using var store = new LocalStore(Path.Combine(dir.FullName, "state.sqlite"));
            store.Set("client_id", "unit-test");
            store.SetAccount("unit-test", JsonSerializer.Serialize(new TraktToken("token", "refresh", DateTimeOffset.UtcNow.AddDays(2))));
            var handler = new Api();
            using var http = new HttpClient(handler);
            var client = new TraktClient(store, http);
            var runner = new SyncRunner(store, new RecentReader(() => null), client);
            using var session = new WatchSession(store, runner, client, _ => throw new Exception("unexpected site check"),
                _ => { }, default);
            var verified = await session.IdentifyAsync(Accounts, RatingSite.Trakt);
            check(verified == (Accounts with { Trakt = "unit-test" }) && handler.HistoryPages == 0 && handler.Posts == 0,
                "Trakt reauthorization checks the bound slug without contacting other providers or reading history");
            var task = new WatchOperation(Movie, RatingSite.Trakt, Movie.Key, true, Now, null, false, "");
            session.Bind(verified);
            runner.Live = true;
            bool denied = false;
            try { await session.WriteAsync(task); }
            catch (WatchFailure e) when (e.Code == "account") { denied = true; }
            check(denied && handler.Posts == 0, "a local account binding alone cannot authorize a write");
            await session.VerifyTargetAsync(RatingSite.Trakt);
            await session.WriteAsync(task);
            await client.WriteWatchAsync(task, () => true, default);
            check(handler.Posts == 1 && handler.At == Now, "Trakt preflight prevents duplicate plays and keeps the original date");
            handler.Bad = true;
            bool blocked = false;
            try { await client.WriteWatchAsync(task, () => true, default); }
            catch (WatchFailure) { blocked = true; }
            check(blocked && handler.Posts == 1, "malformed target history never counts as empty");
            var hit = await client.WatchLookupAsync(Movie.Imdb!, default);
            check(hit?.Title == Movie, "Trakt confirmed IMDb id search");
            check(await client.WatchLookupAsync("tt0000000", default) is null, "mismatched external id rejected");
            var library = await client.WatchLibraryAsync(null, true, _ => { }, default);
            check(library.History.Count == 2 && library.History[Movie.Key].At == Now &&
                library.History["Episode:500"].At is null && library.Ratings[Movie.Key] == 9 &&
                handler.HistoryPages == 3, "complete paged history collapses rewatches, preserving the latest date and unknown dates");
            check(handler.Ends.Count == 3 && handler.Ends.Distinct().Count() == 1 &&
                DateTimeOffset.TryParse(handler.Ends[0], out _),
                "all pages of both movie and episode histories use the same upper time bound");
            var cached = Empty() with { Revision = library.Revision, Trakt = library.History };
            var incremental = await client.WatchLibraryAsync(cached, false, _ => { }, default);
            check(incremental.History.Count == 2 && handler.HistoryPages == 3, "reuse history for unchanged Trakt revisions");
            foreach (var fault in new[] { "short", "repeat", "changed-total", "wrong-page" })
            {
                handler.Fault = fault;
                bool rejected = false;
                try { await client.WatchLibraryAsync(null, true, _ => { }, default); }
                catch (Exception e) when (e is InvalidDataException or WatchFailure) { rejected = true; }
                check(rejected, "Trakt incomplete or repeated pages cannot replace the last snapshot");
            }
            var show = await client.WatchShowAsync("tt0108778", default);
            check(show.Ended && show.Seasons is [{ Count: 1 }] && show.Seasons[0].Complete(Now) &&
                show.Seasons[0].Episodes[0] is { SeasonId: 41, Id: 500, IsFinale: true },
                "Trakt season reads retain official IDs, exclude specials and require complete episode metadata");
        }
        finally { dir.Delete(true); }
    }

    private sealed class Api : HttpMessageHandler
    {
        public int Posts;
        public int HistoryPages;
        public readonly List<string?> Ends = new();
        public string? Fault;
        public bool Bad;
        public DateTimeOffset? At;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            const string found = """[{"type":"movie","movie":{"title":"星际穿越","year":2014,"ids":{"trakt":81,"imdb":"tt0816692"}}}]""";
            var url = request.RequestUri!.AbsolutePath;
            if (url == "/users/settings") return Reply("""{"user":{"ids":{"slug":"unit-test"}}}""");
            if (url is "/sync/history/movies" or "/sync/history/episodes")
                Ends.Add(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["end_at"]);
            if (url.StartsWith("/search/imdb/")) return Reply(found);
            if (url == "/sync/last_activities") return Reply("""
                {"movies":{"watched_at":"2026-12-15T10:00:00Z"},"episodes":{"watched_at":null}}
                """);
            if (url == "/sync/history/movies")
            {
                HistoryPages++;
                bool first = request.RequestUri.Query.Contains("page=1&");
                var data = new
                {
                    id = first || Fault == "repeat" ? 111122223333L : 111122223334L,
                    movie = new { title = Movie.Title, year = Movie.Year, ids = new { trakt = Movie.Id, imdb = Movie.Imdb } },
                    watched_at = first ? Now : Now.AddDays(-10)
                };
                var page = Reply(JsonSerializer.Serialize(new[] { data }));
                page.Headers.Add("X-Pagination-Page", first || Fault == "wrong-page" ? "1" : "2");
                page.Headers.Add("X-Pagination-Item-Count", Fault == "short" || Fault == "changed-total" && !first ? "3" : "2");
                page.Headers.Add("X-Pagination-Page-Count", "2");
                return page;
            }
            if (url == "/sync/history/episodes")
            {
                HistoryPages++;
                return Reply("""
                    [{"id":13,"episode":{"season":1,"number":1,"ids":{"trakt":500,"imdb":"tt1000001"}},
                      "show":{"title":"Friends","year":1994,"ids":{"trakt":10,"imdb":"tt0108778"}},"watched_at":"1970-01-01T00:00:00Z"}]
                    """);
            }
            if (url == "/sync/ratings/movies") return Reply("""[{"rating":9,"movie":{"ids":{"trakt":81}}}]""");
            if (url.StartsWith("/sync/ratings/")) return Reply("[]");
            if (url == "/shows/tt0108778") return Reply("""
                {"title":"Friends","year":1994,"status":"ended","ids":{"trakt":10,"imdb":"tt0108778"}}
                """);
            if (url == "/shows/10/seasons") return Reply("""
                [{"number":0,"episode_count":1,"ids":{"trakt":40}},
                 {"number":1,"episode_count":1,"ids":{"trakt":41},"episodes":[
                  {"season":1,"number":1,"ids":{"trakt":500,"imdb":"tt1000001"},"first_aired":"1994-09-22T10:00:00Z"}]}]
                """);
            if (url == "/sync/history/movies/81") return Reply(Bad ? "{}" : Posts > 0 ? found : "[]");
            if (url != "/sync/history" || request.Method != HttpMethod.Post) throw new InvalidOperationException();
            Posts++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(stop));
            At = body.RootElement.GetProperty("movies")[0].GetProperty("watched_at").GetDateTimeOffset();
            return Reply("""{"added":{"movies":1}}""");
        }
    }

    public static async Task ReadOnlyAsync()
    {
        using var imdb = new WatchService(RatingSite.Imdb);
        using var db = new WatchService(RatingSite.Douban);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var i = imdb.ReadHistoryAsync(null, _ => { }, stop.Token);
        var d = db.ReadHistoryAsync(null, _ => { }, stop.Token);
        await Task.WhenAll(i, d);
        foreach (var item in i.Result.Items.Values.GroupBy(t => t.Kind).Select(g => g.First()))
            if (await imdb.DetailAsync(item.Id, i.Result.Owner, stop.Token) is not { Watched: true })
                throw new Exception("IMDb status not confirmed");
        var demo = await db.DetailAsync("1889243", d.Result.Owner, stop.Token);
        if (demo?.Other != Movie.Imdb) throw new Exception("Douban metadata not confirmed");
        Console.WriteLine($"Verified read-only adapters. IMDb {i.Result.Items.Count}, Douban {d.Result.Items.Count}.");
    }
}
