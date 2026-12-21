using BmhTrakt;
using System.Text.Json;

internal static class WatchRepairChecks
{
    public static void Run(Action<bool, string> check)
    {
        const string series = "tt1234567", old = "tt2000001", current = "tt2000002";
        const string missing = "IMDb · 无法取得指定条目的详情，未能核验。";
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var season = new Media(Kind.Season, 11, "Example", 2024, 10, 2);
        var ep = new Media(Kind.Episode, 13, season.Title, 2024, 10, 2, 13, old, 11, Aired: now.AddDays(-7));
        var data = new WatchSnapshot(new("local-test", "i", "d"), now, now, new(), new(), "", new(), new());
        data.Trakt[ep.Key] = new(ep with { Aired = null, SeasonId = null }, now, series);
        var catalog = new WatchCatalog();
        catalog.Shows[10] = new(10, season.Title, series, true, [new(season, [ep], 24)], now);
        var journal = new WatchJournal { Options = new(Ratings: true) };
        WatchView View() => WatchPlanner.Build(data, catalog, journal);
        var task = View().Rows.Single().Tasks.Single();
        var target = new ExternalEpisode(current, 2, 13, DateOnly.FromDateTime(ep.Aired!.Value.UtcDateTime).AddDays(1));
        EpisodeMatch? Resolve(params ExternalEpisode[] titles) => WatchEpisodeRepair.Resolve(View(), task, series, titles);
        bool Requested() => WatchEpisodeRepair.Requests(View()).Length > 0;

        journal.Errors[task.Key] = missing;
        check(!Requested(), "an unapproved watch cannot request a new IMDb ID");
        journal.Approved.Add(task.Key);
        journal.Errors[task.Key] = "IMDb · 网络连接失败";
        check(!Requested(), "transient errors cannot replace an ID");
        journal.Errors[task.Key] = missing;
        check(WatchEpisodeRepair.Requests(View()) is [{ Task: var source, Series: series }] && source == task,
            "only an approved direct watch with the exact missing-detail error qualifies");
        journal.Excluded.Add(ep.Key);
        check(!Requested(), "an excluded source never requests repair");
        journal.Excluded.Clear();
        data.Ratings[ep.Key] = 8;
        check(!Requested(), "a Trakt vote precludes a watch-only replacement");
        data.Ratings.Clear();
        data.Trakt[ep.Key] = new(ep, now, "tt7654321");
        check(!Requested(), "a conflicting play parent cannot be repaired");
        data.Trakt[ep.Key] = new(ep, now, series);
        check(WatchEpisodeRepair.Resolve(View(), task, "tt7654321", [target]) is null,
            "the returned directory must belong to the requested parent");
        check(Resolve(target, target with { Id = old, Episode = 14 }) is null, "a still-listed old ID is never superseded");
        check(Resolve(target, target with { Id = "tt2000003", Date = null }) is null,
            "a duplicated episode position is ambiguous");
        check(Resolve(target, target with { Episode = 14 }) is null, "a duplicated replacement ID is ambiguous");
        check(Resolve(target with { Date = null }) is null &&
            Resolve(target with { Date = target.Date!.Value.AddDays(1) }) is null,
            "a release date within one day is required");
        check(Resolve(target, target with { Id = "tt2000003", Episode = 14 }) is null,
            "a second release on the same day makes the replacement ambiguous");
        catalog.Titles["Movie:77"] = new(Kind.Movie, 77, "Other", Imdb: current);
        check(Resolve(target) is null, "another assigned owner prevents replacement");
        catalog.Titles.Clear();
        data.Imdb[current] = new(current, "Example", "episode", true, Parent: series, Season: 2, Episode: 13);
        check(Resolve(target) is null, "an existing IMDb watch is not a new target");
        data.Imdb.Clear();
        journal.Excluded.Add("I:" + current);
        check(Resolve(target) is null, "a blocked target is never proposed");
        journal.Excluded.Clear();
        var link = Resolve(target)!;
        check(link is { Replaces: old, BySequence: true, ReviewEvidence: not null } && link.Title == target,
            "a unique date, position and parent yield reviewable evidence");
        catalog.Repairs[ep.Key] = link;
        journal.Approved.Clear();
        journal.Errors.Clear();
        var restored = JsonSerializer.Deserialize<WatchCatalog>(JsonSerializer.Serialize(catalog))!;
        WatchRow Rebuilt() => WatchPlanner.Build(data, restored, journal).Rows.Single(r => r.Key == ep.Key);
        var next = Rebuilt().Tasks.Single();
        check(next is { Id: current, AddWatch: true, ManualReview: true, Rating: null } &&
            next.Key != task.Key && !journal.Approved.Contains(next.Key),
            "restored replacement needs separate approval after the original error is reconciled");
        data.Imdb[current] = new(current, "Example", "episode", true, Parent: series, Season: 2, Episode: 13);
        check(Rebuilt() is { Imdb: true, ImdbId: current, Pending: false }, "receipt survives a restart");
        data.Imdb[current] = data.Imdb[current] with { Rating = 8 };
        check(Rebuilt() is { Imdb: true, Pending: false }, "a rating discovered on receipt does not flow back");
        data.Imdb[current] = data.Imdb[current] with { Episode = 14 };
        check(!WatchEpisodeRepair.Valid(data, restored, ep.Key, link, ep), "a conflicting receipt invalidates repair");
        data.Imdb.Clear();
        check(!WatchEpisodeRepair.Valid(data, restored, ep.Key, link, ep with { Imdb = "tt2000003" }),
            "an updated Trakt ID invalidates the former repair");
        restored.Confirmed[ep.Key] = new(ep, null);
        check(!WatchEpisodeRepair.Valid(data, restored, ep.Key, link, ep), "manual mappings take priority");
    }
}
