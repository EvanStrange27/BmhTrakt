using BmhTrakt;

internal static class WatchCandidateChecks
{
    public static void Run(Action<bool, string> check)
    {
        const string series = "tt1234567", db = "666123";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var m = new Media(Kind.Season, 11, "Example", 2026, 10, 1);
        var first = new Media(Kind.Episode, 1, m.Title, 2026, 10, 1, 1, "tt1000001", m.Id, Aired: now.AddDays(-10));
        var last = first with { Id = 2, Episode = 2, Imdb = "tt1000002", EpisodeType = "season_finale", Aired = now.AddDays(-3) };
        var season = new WatchSeason(m, [first, last], 2);
        var show = new WatchShow(10, m.Title, series, false, [season], now);
        var data = new WatchSnapshot(new("test", "i", "d"), now, now, new(), new(), "", new(), new());
        var cat = new WatchCatalog();
        var journal = new WatchJournal { Options = new(Ratings: true) };
        var detail = new WatchTitle(db, "示例", "series", false, Year: 2026, Other: series, Count: 2);
        cat.Shows.Add(show.Id, show);
        cat.Details[db] = detail;
        data.Douban[db] = new(db, "示例", "entry", true, Rating: 4);
        data.Imdb[series] = new(series, m.Title, "series", true, Rating: 1);
        data.Trakt[first.Key] = new(first, now, series);
        WatchView View() => WatchPlanner.Build(data, cat, journal);
        WatchCandidate[] Candidates() => WatchCandidates.Build(View());

        check(Candidates().Length == 0, "a marked series cannot fill a missing Trakt episode");
        data.Trakt[last.Key] = new(last, now, series);
        var candidate = Candidates().Single();
        check(candidate.Key == m.Key && candidate.Link == new WatchBinding(m, db, series) &&
            candidate.Evidence.Contains(series) && candidate.Evidence.Contains(db) && cat.Confirmed.Count == 0,
            "review joins both sources on one verified season without side effects");
        cat.Confirmed[m.Key] = candidate.Link;
        check(Candidates().Length == 0 && View().Rows.SelectMany(r => r.Tasks).Where(t => t.Rating.HasValue)
            .ToArray() is [{ Site: RatingSite.Trakt, Rating: 8, AddWatch: false, Media.Kind: Kind.Season }],
            "confirmation is idempotent and only the Douban season vote can fill a Trakt season vote");
        cat.Confirmed[m.Key] = new(m, db);
        check(Candidates().Single().Link == candidate.Link, "adding scope retains the confirmed Douban subject");
        cat.Confirmed[m.Key] = new(m, null, series);
        check(Candidates().Single().Link == candidate.Link, "adding a Douban subject retains the confirmed scope");
        cat.Confirmed[m.Key] = new(m, null, "tt7654321");
        check(Candidates().Length == 0, "a conflicting confirmed parent cannot be replaced");
        cat.Confirmed.Clear();
        cat.IgnoredDrafts.Add(m.Key);
        check(Candidates().Length == 0, "a cleared manual match stays cleared");
        cat.IgnoredDrafts.Clear();
        foreach (var key in new[] { first.Key, m.Key, "I:" + series })
        {
            journal.Excluded.Add(key);
            check(Candidates().Length == 0, "exclusion blocks evidence from " + key);
            journal.Excluded.Clear();
        }
        journal.Excluded.Add("D:" + db);
        check(Candidates().Single().Link.Douban is null, "an excluded Douban subject is not proposed");
        journal.Excluded.Clear();
        data.Trakt[last.Key] = new(last, now, "tt7654321");
        check(Candidates().Length == 0, "a conflicting Trakt play parent invalidates the season");
        data.Trakt[last.Key] = new(last, now, series);
        cat.Shows[20] = show with { Id = 20, Seasons = [] };
        check(Candidates().Length == 0, "a reused series ID cannot establish scope");
        cat.Shows.Remove(20);
        cat.Shows[show.Id] = show with { Seasons = [season with { Episodes = [first, last with { EpisodeType = null }] }] };
        check(Candidates().Length == 0, "an unfinished season never supplies complete watch evidence");
        cat.Shows[show.Id] = show;

        var extra = new WatchSeason(m with { Id = 12, Season = 2 },
            [first with { Id = 3, SeasonId = 12, Season = 2, Imdb = "tt1000003" },
             last with { Id = 4, SeasonId = 12, Season = 2, Imdb = "tt1000004" }], 2);
        cat.Shows[show.Id] = show with { Seasons = [season, extra] };
        foreach (var ep in extra.Episodes) data.Trakt[ep.Key] = new(ep, now, series);
        check(Candidates() is [{ Link.Douban: null }, { Link.Douban: null }],
            "matching release year and length on two seasons leaves the unnumbered subject ambiguous");
        cat.Confirmed[m.Key] = new(m, null, series);
        check(Candidates().Single().Link == new WatchBinding(extra.Season, null, series),
            "reviewing one season preserves independent evidence for another");
        cat.Confirmed.Clear();
        cat.Shows[show.Id] = show;
        foreach (var ep in extra.Episodes) data.Trakt.Remove(ep.Key);
        data.Imdb.Clear();
        foreach (var invalid in new[] { detail with { Count = 3 }, detail with { Year = 2025 },
                     detail with { Title = "示例 第二季" }, detail with { Other = last.Imdb } })
        {
            cat.Details[db] = invalid;
            check(Candidates().Length == 0, "season metadata must agree with the premiere");
        }
        cat.Details[db] = detail;
        cat.Details["666124"] = detail with { Id = "666124" };
        check(Candidates().Length == 0, "duplicate candidate subjects remain unresolved");
        cat.Details.Remove("666124");
        var next = season with { Season = m with { Season = 2 },
            Episodes = [first with { Season = 2 }, last with { Season = 2 }] };
        cat.Shows[show.Id] = show with { Seasons = [next] };
        foreach (var ep in next.Episodes) data.Trakt[ep.Key] = new(ep, now, series);
        check(Candidates().Length == 0, "a series ID alone never implies a later season");
        cat.Details[db] = detail with { Other = first.Imdb };
        check(Candidates().Single().Link == new WatchBinding(next.Season, db),
            "a unique premiere with matching year and length can identify a later season");
        SameDayEpisodes(check);
        SeasonCoverage(check);
        DailyEpisodes(check);
    }

    private static void SameDayEpisodes(Action<bool, string> check)
    {
        const string series = "tt1234567";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var season = new Media(Kind.Season, 11, "Test", 2026, 10, 1);
        var a = new Media(Kind.Episode, 1, season.Title, 2026, 10, 1, 1, Aired: now);
        var b = a with { Id = 2, Episode = 2, Imdb = "tt1000002" };
        var group = new WatchSeason(season, [a, b], 2);
        var catalog = new WatchCatalog();
        catalog.Shows[10] = new(10, season.Title, series, true, [group], now);
        var target = new ExternalEpisode("tt1000001", 1, 1, day);
        var other = new ExternalEpisode(b.Imdb!, 1, 2, day);
        var data = new WatchSnapshot(new("test", "i", "d"), now, now, new(), new(), "", new(), new());
        data.Trakt[a.Key] = new(a, now, series);
        data.Trakt[b.Key] = new(b, now, series);
        data.Imdb[series] = new(series, season.Title, "series", true);
        var journal = new WatchJournal { Options = new(Ratings: true) };
        WatchRow Row(Media ep) => WatchPlanner.Build(data, catalog, journal).Rows.Single(r => r.Key == ep.Key);
        var prior = Row(b).Tasks.Single();
        catalog.EpisodeIds[series] = new(now, [target, other]);
        check(Row(a).Tasks is [{ ManualReview: true, Site: RatingSite.Imdb, AddWatch: true, Rating: null,
                Link.ByPosition: true }] && Row(b).Tasks.Single() == prior,
            "full-season same-day evidence adds a reviewed watch without touching the existing operation");
        data.Imdb[target.Id] = new(target.Id, a.Title, "episode", true, Parent: series, Season: 1, Episode: 1);
        check(Row(a) is { Imdb: true, Pending: false, NeedsMatch: false }, "a successful receipt retains its match");
        data.Imdb[target.Id] = data.Imdb[target.Id] with { Episode = 2 };
        check(Row(a).NeedsMatch, "a contradictory IMDb receipt never confirms a position");
        data.Imdb.Remove(target.Id);
        data.Ratings[a.Key] = 8;
        check(Row(a).NeedsMatch, "an inferred position cannot transfer a vote");
        data.Ratings.Clear();
        data.Trakt.Remove(b.Key);
        check(Row(a).NeedsMatch, "an incomplete Trakt history cannot use same-day matching");
        data.Trakt[b.Key] = new(b, now, series);
        catalog.EpisodeIds[series] = new(now, [target, other with { Id = "tt1000010" }]);
        check(Row(a).NeedsMatch, "a conflicting existing ID invalidates the season");
        catalog.EpisodeIds[series] = new(now, [target with { Date = day.AddDays(2) }, other]);
        check(Row(a).NeedsMatch, "a date discrepancy rejects the new match");
        catalog.EpisodeIds[series] = new(now, [target, other]);
        catalog.Titles["Movie:7"] = new(Kind.Movie, 7, "Conflict", Imdb: target.Id);
        check(Row(a).NeedsMatch, "the position fallback cannot reuse an assigned ID");
    }

    private static void SeasonCoverage(Action<bool, string> check)
    {
        const string series = "tt1234567";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var season = new Media(Kind.Season, 11, "Example", 2026, 10, 1);
        var eps = Enumerable.Range(1, 4).Select(n => new Media(Kind.Episode, n, season.Title, 2026, 10, 1, n,
            SeasonId: 11, Aired: now.AddDays(-50 + 7 * n))).ToArray();
        var premiere = DateOnly.FromDateTime(eps[0].Aired!.Value.UtcDateTime);
        var titles = eps.Select(e => new ExternalEpisode("tt100000" + e.Episode, 1, e.Episode,
            e.Episode == 1 ? premiere : null)).ToArray();
        var cat = new WatchCatalog();
        cat.Shows[10] = new(10, season.Title, series, true, [new(season, eps, 4)], now);
        cat.EpisodeIds[series] = new(now, titles);
        var data = new WatchSnapshot(new("test", "i", "d"), now, now, new(), new(), "", new(), new());
        foreach (var ep in eps) data.Trakt[ep.Key] = new(ep, now, series);
        data.Imdb[series] = new(series, season.Title, "series", true, Rating: 7, Year: 2026);
        var journal = new WatchJournal { Options = new(Ratings: true, Automatic: true) };
        WatchView View() => WatchPlanner.Build(data, cat, journal);
        WatchOperation[] Extra() => View().Rows.Where(r => r.Pending).SelectMany(r => r.Tasks)
            .Where(t => t.Link?.ReviewEvidence is not null).ToArray();
        var extra = Extra();
        check(extra.Length == 3 && extra.All(t => t is { ManualReview: true, Site: RatingSite.Imdb,
            AddWatch: true, Rating: null } && !journal.Approved.Contains(t.Key)),
            "matching whole-season coverage only proposes manual watches, with no inherited ratings");
        var one = extra[0];
        data.Imdb[one.Id] = new(one.Id, one.Media.Title, "episode", true, Parent: series,
            Season: 1, Episode: one.Media.Episode);
        check(Extra().Length == 2 && View().Rows.Single(r => r.Key == one.Media.Key) is { Imdb: true, Pending: false },
            "coverage evidence survives a matching receipt");
        data.Imdb[one.Id] = data.Imdb[one.Id] with { Rating = 8 };
        check(!View().Rows.SelectMany(r => r.Tasks).Any(t => t.Media.Key == one.Media.Key),
            "a later IMDb score never flows back through a coverage link");
        data.Imdb.Remove(one.Id);
        data.Trakt.Remove(eps[^1].Key);
        check(Extra().Length == 0, "an IMDb series mark does not establish full watch coverage");
        data.Trakt[eps[^1].Key] = new(eps[^1], now, series);
        cat.EpisodeIds[series] = new(now, titles[..^1]);
        check(Extra().Length == 0, "a partial season directory cannot prove complete coverage");
        cat.EpisodeIds[series] = new(now.AddDays(-9), titles);
        check(Extra().Length == 0, "an expired directory cannot establish new matches");
        cat.EpisodeIds[series] = new(now, [titles[0]]);
        check(Extra() is [{ Media.Episode: 1, ManualReview: true }], "a unique premiere can stand alone");
        cat.EpisodeIds[series] = new(now, [titles[0] with { Date = premiere.AddDays(1) }]);
        check(Extra().Length == 0, "a lone premiere requires an exact release date");
        cat.EpisodeIds[series] = new(now, [titles[0], titles[1], titles[2], titles[3] with { Episode = 3 }]);
        check(Extra().Length == 0, "reused positions prevent season coverage");
    }

    private static void DailyEpisodes(Action<bool, string> check)
    {
        const string series = "tt1234567";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        var cat = new WatchCatalog();
        var data = new WatchSnapshot(new("test", "i", "d"), now, now, new(), new(), "", new(), new());
        var journal = new WatchJournal();
        data.Imdb[series] = new(series, "Daily", "series", true, Year: 2026);
        var titles = Enumerable.Range(1, 14).Select(n => new ExternalEpisode($"tt{1000000 + n}", 1, n,
            day.AddDays(n - 20))).ToArray();
        WatchSeason Group(int season, int start, int count, bool absolute = false)
        {
            var eps = Enumerable.Range(start, count).Select(i => new Media(Kind.Episode, i, "Daily", 2026, 10,
                season, absolute ? i : i - start + 1, i is 1 or 3 or 5 or >= 12 ? titles[i - 1].Id : null,
                10 + season, Aired: now.AddDays(i - 21))).ToArray();
            foreach (var ep in eps) data.Trakt[ep.Key] = new(ep, now, series);
            return new(new(Kind.Season, 10 + season, "Daily", 2026, 10, season), eps, count);
        }
        var show = new WatchShow(10, "Daily", series, true, [Group(1, 1, 5), Group(2, 6, 6), Group(3, 12, 3)], now);
        cat.Shows[10] = show;
        cat.EpisodeIds[series] = new(now, titles);
        WatchOperation[] Extra() => WatchPlanner.Build(data, cat, journal).Rows.Where(r => r.Pending)
            .SelectMany(r => r.Tasks).Where(t => t.Link?.ReviewEvidence is not null).ToArray();
        var extra = Extra();
        check(extra.Length == 8 && extra.Count(t => t.Media.Season == 2) == 6 &&
            extra.All(t => t.ManualReview && t.Link!.Title.Episode == t.Media.Id && t.Rating is null),
            "direct anchors bound same-season gaps and consecutive daily airings across seasons");
        data.Imdb[titles[0].Id] = new(titles[0].Id, "Daily", "episode", true);
        check(Extra().Length == 8, "old direct-ID receipts do not need inferred metadata");
        data.Imdb[titles[0].Id] = data.Imdb[titles[0].Id] with { Parent = "tt7654321" };
        check(Extra().Length == 0, "conflicting anchor metadata invalidates the sequence");
        data.Imdb.Remove(titles[0].Id);
        var duplicate = titles.ToArray();
        duplicate[7] = duplicate[7] with { Date = duplicate[8].Date };
        cat.EpisodeIds[series] = new(now, duplicate);
        check(Extra().All(t => t.Media.Season != 2), "ambiguous dates break a short run");
        cat.EpisodeIds[series] = new(now, titles);
        journal.Excluded.Add("Episode:11");
        check(Extra().Length == 0, "excluded sources cannot prove a complete watching range");
        journal.Excluded.Clear();
        cat.Shows[10] = show with { Seasons = [Group(1, 1, 5), Group(2, 6, 6, true), Group(3, 12, 3, true)] };
        check(Extra().Length == 8, "absolute episode numbering may span Trakt seasons");
        var wrongDate = titles.ToArray();
        wrongDate[6] = wrongDate[6] with { Date = day.AddDays(-100) };
        cat.EpisodeIds[series] = new(now, wrongDate);
        check(!Extra().Any(t => t.Media.Id == 7), "absolute numbering alone cannot overcome a conflicting date");
    }
}
