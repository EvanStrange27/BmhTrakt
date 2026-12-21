using BmhTrakt;
using System.Text.Json;

internal static class WatchEditionChecks
{
    private const string Series = "tt1234567", Alternate = "tt7654321", Replacement = "tt4000006";

    public static async Task RunAsync(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2026-12-15T18:00:00+08:00");
        var season = new Media(Kind.Season, 11, "Edition", 2025, 10, 1);
        var eps = Enumerable.Range(1, 10).Select(n => new Media(Kind.Episode, n, season.Title, 2025, 10, 1, n,
            $"tt{2000000 + n}", 11, Aired: now.AddDays(-100 + n * 7))).ToArray();
        var original = eps[5];
        var show = new WatchShow(10, season.Title, Series, true, [new(season, eps, eps.Length)], now);
        var catalog = new WatchCatalog();
        catalog.Shows[10] = show;
        var data = new WatchSnapshot(new("t", "i", "d"), now, now, new(), new(), "", new(), new());
        data.Imdb[Series] = new(Series, "First", "series", true, Rating: 8);
        data.Imdb[Alternate] = new(Alternate, "Second", "series", true, Rating: 4);
        foreach (var ep in eps)
        {
            data.Trakt[ep.Key] = new(ep, now, Series);
            if (ep != original) data.Imdb[ep.Imdb!] = new(ep.Imdb!, ep.Title, "episode", true);
        }
        var journal = new WatchJournal { Options = new(Ratings: true, Automatic: true) };
        WatchView View() => WatchPlanner.Build(data, catalog, journal);
        var task = View().Rows.Single(r => r.Key == original.Key).Tasks.Single();
        journal.Approved.Add(task.Key);
        journal.Errors[task.Key] = "IMDb · 无法取得指定条目的详情，未能核验。";
        var first = eps.Select(e => new ExternalEpisode($"tt{3000000 + e.Id}", 1, e.Episode, null)).ToArray();
        var second = eps.Select(e => new ExternalEpisode(e == original ? Replacement : e.Imdb!,
            e.Id <= 5 ? 1 : 2, (e.Id - 1) % 5 + 1, null)).ToArray();
        var session = new DirectorySession(second);
        check(WatchEditionRepair.RequiresEditionCheck(View(), task, Series, first) &&
            !WatchEditionRepair.RequiresEditionCheck(View(), task, Series, second),
            "a disjoint complete set takes precedence over an apparently matching premiere date");
        Task<EpisodeMatch?> Resolve() => WatchEditionRepair.ResolveAsync(View(), task, Series, first, session);
        var proposal = (await Resolve())!;
        check(proposal is { Series: Alternate, Replaces: not null, BySequence: true, ReviewEvidence: not null,
                Title: { Id: Replacement, Season: 2, Episode: 1 }, Edition.OriginalSeries: Series } &&
            proposal.Replaces == original.Imdb && session.Lookups.SequenceEqual([eps[0].Imdb, eps[4].Imdb, eps[^1].Imdb]) &&
            session.Directories == 1 && catalog.Repairs.Count == 0,
            "only the unmatched global ordinal becomes a candidate after three independent IMDb samples");
        var reads = session.Lookups.Count;
        first[0] = first[0] with { Id = eps[0].Imdb! };
        check(await Resolve() is null && session.Lookups.Count == reads, "an overlapping first directory stops the fallback");
        first[0] = first[0] with { Id = "tt3000001" };
        catalog.Shows[10] = show with { Ended = false };
        check(await Resolve() is null, "in-progress shows cannot use edition evidence");
        catalog.Shows[10] = show;
        data.Trakt.Remove(eps[1].Key);
        check(await Resolve() is null, "every Trakt play must be independently recorded");
        data.Trakt[eps[1].Key] = new(eps[1], now, Series);
        data.Imdb.Remove(eps[1].Imdb!);
        check(await Resolve() is null, "two missing watches cannot be resolved by elimination");
        data.Imdb[eps[1].Imdb!] = new(eps[1].Imdb!, "Episode", "episode", true);
        journal.Excluded.Add(eps[3].Key);
        check(await Resolve() is null, "an excluded reference episode cannot be used");
        journal.Excluded.Clear();
        data.Imdb[Alternate] = data.Imdb[Alternate] with { Watched = false };
        check(await Resolve() is null, "both parent watches must be present");
        data.Imdb[Alternate] = data.Imdb[Alternate] with { Watched = true };
        session.Disagree = true;
        check(await Resolve() is null, "the sampled parent IDs must agree");
        session.Disagree = false;
        session.Directory = [.. second, new("tt8000001", 0, 1, null)];
        check(await Resolve() is null, "a special or additional title cannot supply the missing episode");
        session.Directory = second.Select(t => t.Id == eps[2].Imdb ? t with { Id = "tt8000002" } : t).ToArray();
        check(await Resolve() is null, "one unrelated member invalidates set equivalence");
        session.Directory = second.Select(t => t.Episode == 2 && t.Season == 2 ? t with { Episode = 8 } : t).ToArray();
        check(await Resolve() is null, "gaps in the alternative episode numbers invalidate the proof");
        session.Directory = second.Select(t => t.Id == Replacement ? t with { Id = eps[6].Imdb! } :
            t.Id == eps[6].Imdb ? t with { Id = Replacement } : t).ToArray();
        check(await Resolve() is null, "a unique item at a different global position is insufficient");
        session.Directory = second;
        catalog.Titles["Movie:8"] = new(Kind.Movie, 8, "Other", Imdb: Replacement);
        check(await Resolve() is null, "the unmatched target cannot already be owned");
        catalog.Titles.Clear();

        catalog.Repairs[original.Key] = proposal;
        journal.Approved.Clear();
        journal.Errors.Clear();
        catalog = JsonSerializer.Deserialize<WatchCatalog>(JsonSerializer.Serialize(catalog))!;
        var rebuilt = View();
        var next = rebuilt.Rows.Where(r => r.Pending).SelectMany(r => r.Tasks).Single();
        check(next is { Id: Replacement, Site: RatingSite.Imdb, Rating: null, AddWatch: true, ManualReview: true } &&
            next.Key != task.Key && !journal.Approved.Contains(next.Key) && catalog.Confirmed.Count == 0 &&
            WatchCandidates.Build(rebuilt).Length == 0, "a restart keeps a single reviewed watch and no new season scopes");
        data.Imdb[Replacement] = new(Replacement, "Correct", "episode", true, Rating: 9, Parent: Alternate, Season: 2, Episode: 1);
        check(View().Rows.Single(r => r.Key == original.Key) is { Imdb: true, Pending: false } &&
            data.Imdb[Series].Rating == 8 && data.Imdb[Alternate].Rating == 4,
            "a verified receipt never transfers its score or merges the two series");
        var saved = catalog.Repairs[original.Key];
        bool Valid() => WatchEpisodeRepair.Valid(data, catalog, original.Key, saved, original, journal);
        journal.Excluded.Add("I:" + Alternate);
        check(!Valid(), "a later exclusion invalidates the persisted proof");
        journal.Excluded.Clear();
        data.Imdb[Replacement] = data.Imdb[Replacement] with { Parent = Series };
        check(!Valid(), "a receipt must belong to the verified alternate edition");
        data.Imdb.Remove(Replacement);
        saved.Edition!.Directory[1] = saved.Edition.Directory[1] with { Id = "tt5555555" };
        check(!Valid(), "the persisted directory is rechecked on every rebuild");
    }

    private sealed class DirectorySession : IWatchSession
    {
        private readonly ExternalEpisode[] samples;
        public DirectorySession(ExternalEpisode[] directory) => samples = Directory = directory;
        public ExternalEpisode[] Directory;
        public bool Disagree;
        public List<string> Lookups { get; } = [];
        public int Directories;
        public Task<WatchTitle?> DetailAsync(RatingSite site, string id)
        {
            if (site != RatingSite.Imdb) throw new InvalidOperationException();
            Lookups.Add(id);
            var slot = samples.Single(e => e.Id == id);
            return Task.FromResult<WatchTitle?>(new(id, "Episode", "episode", true,
                Parent: Disagree && id == samples[4].Id ? "tt9999999" : Alternate,
                Season: slot.Season, Episode: slot.Episode));
        }
        public Task<ExternalEpisode[]> EpisodesAsync(string imdb)
        {
            if (imdb != Alternate) throw new InvalidOperationException();
            Directories++;
            return Task.FromResult(Directory);
        }
        public void Dispose() { }
        public void Bind(WatchAccounts profile) => throw new InvalidOperationException();
        public Task VerifyTargetAsync(RatingSite site) => throw new InvalidOperationException();
        public Task<WatchAccounts> IdentifyAsync(WatchAccounts? previous, RatingSite? changed) => throw new InvalidOperationException();
        public Task<WatchSnapshot> ScanAsync(WatchSnapshot? prior, bool ratings) => throw new InvalidOperationException();
        public Task<WatchLookup?> LookupAsync(string imdb) => throw new InvalidOperationException();
        public Task<Media> MovieAsync(string slug) => throw new InvalidOperationException();
        public Task<WatchShow> ShowAsync(string slug) => throw new InvalidOperationException();
        public Task<WatchTitle?> SearchAsync(string imdb) => throw new InvalidOperationException();
        public Task<WatchReceipt> WriteAsync(WatchOperation task) => throw new InvalidOperationException();
    }
}
