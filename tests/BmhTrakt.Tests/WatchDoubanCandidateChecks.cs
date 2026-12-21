using BmhTrakt;

internal static class WatchDoubanCandidateChecks
{
    public static void Run(Action<bool, string> check)
    {
        const string series = "tt98987001", db = "99667001";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var season = new Media(Kind.Season, 87, "Example", 2025, 51, 2);
        var a = new Media(Kind.Episode, 410, season.Title, 2025, 51, 2, 1, "tt98987002", season.Id, Aired: now.AddDays(-14));
        var b = a with { Id = 411, Episode = 2, Imdb = "tt98987003", Aired = now.AddDays(-7) };
        var group = new WatchSeason(season, [a, b], 2);
        var show = new WatchShow(51, season.Title, series, true, [group], now);
        var data = new WatchSnapshot(new("test", "i", "d"), now, now, new(), new(), "", new(), new());
        var catalog = new WatchCatalog();
        var journal = new WatchJournal { Options = new(Ratings: true) };
        var detail = new WatchTitle(db, "示例××", "series", false, Year: 2026, Other: a.Imdb, Count: 2);
        catalog.Shows.Add(show.Id, show);
        catalog.Details[db] = detail;
        data.Douban[db] = new(db, detail.Title, "entry", true, Rating: 4);
        WatchView View() => WatchPlanner.Build(data, catalog, journal);
        WatchCandidate[] Candidates() => WatchCandidates.Build(View());
        var candidate = Candidates().Single();
        check(candidate.Link == new WatchBinding(season, db, VerifyEpisodes: true) && candidate.Evidence.Contains(a.Imdb!) &&
            candidate.Evidence.Contains("各补 2 集") && catalog.Confirmed.Count == 0 && journal.Approved.Count == 0,
            "one premiere, matching year and count propose a Douban-source season without approving any writes");
        catalog.Confirmed[season.Key] = candidate.Link;
        var tasks = View().Rows.SelectMany(r => r.Tasks).ToArray();
        check(tasks.Length == 4 && tasks.Count(t => t.Site == RatingSite.Trakt) == 2 &&
            tasks.Count(t => t.Site == RatingSite.Imdb) == 2 && tasks.All(t => t.ManualReview && t.AddWatch &&
                t.Rating is null && t.Link?.Series == series && t.Link.Title.Id == t.Media.Imdb &&
                t.Link.Title.Season == 2 && t.Link.Title.Episode == t.Media.Episode) && Candidates().Length == 0,
            "new watches carry the exact series and episode identifiers and never inherit the season score");
        catalog.Details[db] = detail with { Other = b.Imdb };
        check(View().Rows.All(r => !r.Pending), "a changed premiere stops expansion after review");
        catalog.Confirmed.Clear();
        foreach (var invalid in new[] { detail with { Count = null }, detail with { Year = 2025 },
                     detail with { Title = "示例 第三季" }, detail with { Other = series }, detail with { Other = b.Imdb },
                     detail with { Kind = "movie" } })
        {
            catalog.Details[db] = invalid;
            check(Candidates().Length == 0, "a missing or inconsistent season anchor is rejected");
        }
        catalog.Details[db] = detail;
        catalog.Details["99667002"] = detail with { Id = "99667002" };
        check(Candidates().Length == 0, "a premiere shared by multiple subjects is ambiguous");
        catalog.Details.Remove("99667002");
        catalog.Titles["Movie:30"] = new(Kind.Movie, 30, "Conflict", Imdb: a.Imdb);
        check(Candidates().Length == 0, "a premiere reused as a movie cannot identify the season");
        catalog.Titles.Clear();
        journal.Removed.Add("I:" + a.Imdb);
        check(Candidates().Length == 0, "a manually removed watch is not reintroduced by a new source");
        journal.Removed.Clear();
        foreach (var invalid in new[] { b with { Imdb = null }, b with { Imdb = a.Imdb }, b with { SeasonId = 12 },
                     b with { Aired = now.AddDays(1) }, b with { Episode = 3 } })
        {
            catalog.Shows[show.Id] = show with { Seasons = [group with { Episodes = [a, invalid] }] };
            check(Candidates().Length == 0, "every episode needs a complete and unique direct ID in this season");
        }
        catalog.Shows[show.Id] = show;
        foreach (var key in new[] { a.Key, season.Key, "D:" + db, "I:" + b.Imdb, "I:" + series })
        {
            journal.Excluded.Add(key);
            check(Candidates().Length == 0, "excluded sources and destinations are not reintroduced");
            journal.Excluded.Clear();
            catalog.IgnoredDrafts.Add(key);
            check(Candidates().Length == 0, "explicitly cleared mappings stay cleared");
            catalog.IgnoredDrafts.Clear();
        }
        catalog.Confirmed[a.Key] = new(a, null);
        check(Candidates().Length == 0, "manual episode assignments are not replaced");
        catalog.Confirmed.Clear();
        catalog.EpisodeIds[series] = new(now, [new(a.Imdb!, 1, 1, null), new(b.Imdb!, 2, 2, null)]);
        check(Candidates().Length == 0, "incompatible IMDb episode numbering blocks expansion");
        catalog.EpisodeIds[series] = new(now, [new(a.Imdb!, 2, 1, null), new(b.Imdb!, 2, 2, null),
            new("tt98987004", 2, 1, null)]);
        check(Candidates().Length == 0, "a second premiere at the same IMDb position is ambiguous");
        catalog.EpisodeIds.Clear();

        var single = season with { Season = 1, Year = 2026 };
        var only = new WatchSeason(single, [a with { Season = 1 }, b with { Season = 1 }], 2);
        catalog.Shows[show.Id] = show with { Seasons = [only] };
        catalog.Details[db] = detail with { Other = series, Count = null };
        data.Imdb[series] = new(series, show.Title, "series", true, Year: 2026);
        foreach (var ep in only.Episodes) data.Trakt[ep.Key] = new(ep, now, series);
        var index = new WatchIndex();
        index.ByDouban[db] = new(series);
        index.ByImdb[new(series)] = db;
        WatchCandidate Scope()
        {
            var view = View();
            var proposals = WatchCandidates.Build(view).ToList();
            WatchDoubanCandidates.Add(view, proposals, index);
            return proposals.Single();
        }
        check(Scope().Link.Douban is null, "without episode coverage a series mark alone cannot fill a missing count");
        foreach (var ep in only.Episodes)
            data.Imdb[ep.Imdb!] = new(ep.Imdb!, ep.Title, "episode", true, Parent: series, Season: 1, Episode: ep.Episode);
        index.ByImdb.Clear();
        check(Scope().Link.Douban is null, "the reverse link must independently point to the same Douban subject");
        index.ByImdb[new(series)] = db;
        data.Imdb[series] = data.Imdb[series] with { Year = 2024 };
        check(Scope().Link.Douban is null, "a different release year may signal an alternate version");
        data.Imdb[series] = data.Imdb[series] with { Year = 2026 };
        data.Imdb[a.Imdb!] = data.Imdb[a.Imdb!] with { Parent = "tt98987999" };
        check(Scope().Link.Douban is null, "a conflicting IMDb parent blocks a scope-only association");
        data.Imdb[a.Imdb!] = data.Imdb[a.Imdb!] with { Parent = series };
        var scope = Scope();
        check(scope.Link == new WatchBinding(single, db, series, ScopeOnly: true),
            "an ended one-season show with independent watches only gains a non-expanding score association");
        catalog.Confirmed[single.Key] = scope.Link;
        check(View().Rows.SelectMany(r => r.Tasks).ToArray() is
                [{ Site: RatingSite.Trakt, Rating: 8, AddWatch: false, Media.Kind: Kind.Season }],
            "the series association preserves the existing scope and adds no watches");
        data.Imdb.Remove(b.Imdb!);
        data.Trakt.Remove(b.Key);
        check(View().Rows.All(r => !r.Pending), "a later removal does not expand a scope-only association");
    }
}
