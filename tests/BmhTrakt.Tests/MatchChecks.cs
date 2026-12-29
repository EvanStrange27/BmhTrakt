using System.IO;
using System.Net;
using System.Text;
using BmhTrakt;

internal static class MatchChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var dir = Directory.CreateTempSubdirectory("match-tests-");
        try
        {
            string path = Path.Combine(dir.FullName, "state.sqlite");
            var film = new RecentItem("同名 & 电影", 2024, null, null, 35);
            var card = new RecentItem("Example", null, null, 4, 47);
            var next = card with { Episode = 5 };
            using (var store = new LocalStore(path))
            {
                store.Set("client_id", "test-client");
                var matches = new PendingMatches(store);
                matches.Observe([card, next, film], [card, next, film]);
                check(matches.SetDeleted(card.Key, true) && !matches.SetDeleted("unknown", true), "delete requires an exact pending card");
                matches.MarkNotified(matches.Read());
            }
            using var reopened = new LocalStore(path);
            using var handler = new Catalog();
            using var http = new HttpClient(handler);
            var client = new TraktClient(reopened, http);
            var runner = new SyncRunner(reopened, new RecentReader(() => null), client);
            var pending = runner.Mappings;
            var moved = card with { Progress = 61 };
            pending.Observe([moved, next], [moved, next]);
            check(pending.Read().Length == 2 && pending.Read().All(m => m.Notified && m.Item.Key != card.Key) &&
                pending.Read(true).Single().Item == moved && !await runner.SaveMappingAsync(card, "101", 2, default) &&
                handler.Paths.Count == 0, "deleted cards stay quiet across restart and progress changes without hiding another episode");
            check(pending.SetDeleted(card.Key, false) && pending.Read().Length == 3 && pending.Read(true).Length == 0,
                "restoring just the requested card preserves its current progress");
            reopened.SetJson("unmatched:" + film.TitleKey, DateTimeOffset.UtcNow.AddDays(1));
            var movies = await client.RecentChoicesAsync(film, film.Title, default);
            check(movies is [{ Target: "https://trakt.tv/movies/12" }, { Target: "https://trakt.tv/movies/11" }] &&
                handler.Paths.Single().Contains("%26") && !handler.Paths.Single().Contains("years=") &&
                (await client.ResolveAsync([film], default)).Unmatched.Single() == film,
                "manual search escapes input, ranks release years and ignores wrong types, bad IDs and duplicates without altering automatic matching");
            var shows = await client.RecentChoicesAsync(card, card.Title, default);
            var seasons = await client.MatchSeasonsAsync(TraktSearch.For(card), shows.Single().ShowId!.Value, card.Title, default);
            check(shows is [{ ShowId: 101 }] && seasons is [{ Target: "https://trakt.tv/shows/101/seasons/2" }] &&
                reopened.Get("mapping:" + card.TitleKey) is null && reopened.Get("season:" + card.Key) is null,
                "the user picks an explicit season containing the episode, with no automatic mapping");
            var explicitCard = card with { Season = 2 };
            check((await client.RecentChoicesAsync(explicitCard, "alias", default)).Single().Target == seasons[0].Target &&
                (await client.MatchTitlesAsync(new(Kind.Episode, null, 2, 4), "alias", default)).Single().Target ==
                "https://trakt.tv/shows/101/seasons/2/episodes/4", "playback and cross-platform suggestions use the correct link granularity");
            reopened.SetJson("title:" + card.TitleKey, new Media(Kind.Episode, 101, card.Title));
            check((await client.RecentChoicesAsync(card, card.Title, default)).Single().Target == seasons[0].Target &&
                !await runner.SaveMappingAsync(card, "101", 1, default) && reopened.Get("mapping:" + card.TitleKey) is null &&
                await runner.SaveMappingAsync(card, "101", 2, default) && reopened.Get("season:" + card.Key) == "2" &&
                pending.Read().All(m => m.Item.Key != card.Key) && reopened.Queue().Count == 0,
                "known series offer seasons directly and selection still goes through episode validation and rollback");
            pending.SetDeleted(next.Key, true);
            pending.Observe([next], []);
            check(pending.Read(true).Length == 0, "automatic resolution clears a deletion marker");
            CrossPlatform(reopened, runner, client, check);
        }
        finally { dir.Delete(true); }
    }

    private static void CrossPlatform(LocalStore store, SyncRunner runner, TraktClient client, Action<bool, string> check)
    {
        var snapshot = WatchChecks.Empty();
        var now = snapshot.At;
        var catalog = new WatchCatalog();
        var journal = new WatchJournal();
        var movie = new Media(Kind.Movie, 700, "Test Movie", 2021, Imdb: "tt9870000000");
        snapshot.Trakt[movie.Key] = new(movie, now);
        snapshot.Douban["372"] = new("372", movie.Title, "entry", true, now);
        var ep = new Media(Kind.Episode, 710, "Series", 2019, 72, 1, 5, Aired: now);
        const string parent = "tt1234567890";
        snapshot.Trakt[ep.Key] = new(ep, now, parent);
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        catalog.EpisodeIds[parent] = new(now, [new("tt1000000", 1, 5, null), new("tt1000001", 2, 1, day),
            new("tt1000002", 2, 2, day.AddDays(10)), new("invalid", 1, 5, day)]);
        var data = WatchPlanner.Build(snapshot, catalog, journal);
        var hints = WatchSuggestions.For(data, data.Rows.Single(r => r.Key == ep.Key), RatingSite.Imdb);
        check(hints.Local is [{ Target: "https://www.imdb.com/title/tt1000000/" }, { Detail: var detail }] &&
            detail.Contains("季集号不同") && catalog.Confirmed.Count == 0 && journal.Approved.Count == 0,
            "IMDb candidates distinguish dates from positions and never create matches or approvals");
        var source = data.Rows.Single(r => r.Key == "D:372");
        var partial = data.Rows.Single(r => r.Key == movie.Key);
        check(WatchSuggestions.For(data, source, RatingSite.Trakt).Local.Single().Target == "https://trakt.tv/movies/700" &&
            WatchSuggestions.For(data, partial, RatingSite.Douban).Local.Single().Target == "https://movie.douban.com/subject/372/" &&
            source.NeedsMatch && partial.NeedsMatch, "same-title suggestions work in both directions without joining observations");
        check(WatchSuggestions.ForRating(data, movie, RatingSite.Imdb).Single().Target == RatingSites.ImdbTitle(movie.Imdb) &&
            WatchSuggestions.ForRating(data, movie, RatingSite.Douban).Single().Target == "https://movie.douban.com/subject/372/" &&
            WatchSuggestions.ForRating(data, ep, RatingSite.Imdb).SequenceEqual(hints.Local) &&
            WatchSuggestions.ForRating(null, movie, RatingSite.Douban).Length == 0,
            "ratings can review known links and suggested targets when a matching preview is available");
        var task = partial.Tasks.Single();
        journal.Approved.Add(task.Key);
        store.SetAccount(snapshot.Accounts.Trakt);
        var storage = new WatchStorage(store);
        storage.Activate(snapshot.Accounts);
        storage.Save(snapshot);
        storage.Save(snapshot.Accounts, catalog);
        storage.Save(snapshot.Accounts, journal);
        var controller = new WatchController(store, runner, client, _ => throw new Exception("unexpected site query"), default);
        var view = controller.View!;
        var selection = view.Rows.Where(r => r.Key == partial.Key || r.Key == source.Key).ToArray();
        check(controller.SetMatchDeleted(view, selection, true) &&
            storage.Load()!.Rows.Single(r => r.Key == partial.Key) is { MatchDeleted: true, Pending: true, Done: false } &&
            controller.View!.Journal.Approved.SetEquals([task.Key]) && controller.Items("match").Count() == 1 &&
            controller.Items("deleted").Count() == 2 && controller.Items("pending").Count() == 1,
            "deleting multiple match reminders leaves approved tasks and other pending matches intact");
    }

    private sealed class Catalog : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            if (request.Method != HttpMethod.Get || request.Headers.Authorization is not null)
                throw new InvalidOperationException("unexpected authenticated request or write");
            Paths.Add(request.RequestUri!.PathAndQuery);
            var content = request.RequestUri.AbsolutePath switch
            {
                "/search/movie" => """
                    [{"movie":{"title":"同名 & 电影","year":1994,"ids":{"trakt":11}}},
                     {"movie":{"title":"同名 & 电影","year":2024,"ids":{"trakt":12}}},
                     {"movie":{"title":"同名 & 电影","year":2024,"ids":{"trakt":12}}},
                     {"movie":{"title":"Invalid","ids":{"trakt":0}}},
                     {"type":"show","show":{"title":"Other","ids":{"trakt":5}}}]
                    """,
                "/search/show" => """[{"type":"show","show":{"title":"Example","ids":{"trakt":101}}}]""",
                "/shows/101" => """{"title":"Example","ids":{"trakt":101}}""",
                "/shows/101/seasons" => """
                    [{"number":0,"episodes":[]},{"number":1,"episode_count":2,"episodes":[]},
                    {"number":2,"episode_count":4,"episodes":[{"number":4,"first_aired":"2021-01-01","ids":{"trakt":821}}]}]
                    """,
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "application/json") });
        }
    }
}
