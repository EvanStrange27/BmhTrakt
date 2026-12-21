using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BmhTrakt;

// Only a single missing watch can use this evidence. Never register a
// relationship between the two series or share their scores or season scopes.
internal sealed record WatchEditionSlot(string Id, int Season, int Episode);
internal sealed record WatchEditionEvidence(string OriginalSeries, string SourceDigest,
    string[] OriginalIds, WatchEditionSlot[] Directory, WatchEditionSlot[] Samples);

internal static class WatchEditionRepair
{
    public static bool RequiresEditionCheck(WatchView view, WatchOperation task, string series,
        ExternalEpisode[] originalDirectory) =>
        Source(view.Snapshot, view.Catalog, task.Media, series,
            originalDirectory.Select(t => t.Id).ToArray(), view.Journal) is not null;

    public static async Task<EpisodeMatch?> ResolveAsync(WatchView view, WatchOperation task, string series,
        ExternalEpisode[] originalDirectory, IWatchSession session)
    {
        var (data, catalog, journal, rows) = view;
        if (!WatchEpisodeRepair.Requests(view).Contains((task, series))) return null;
        var originalIds = originalDirectory.Select(t => t.Id).ToArray();
        var local = Source(data, catalog, task.Media, series, originalIds, journal);
        if (local is null) return null;
        var owners = rows.Where(r => r.ImdbId is not null).ToLookup(r => r.ImdbId!);
        if (local.Any(e => owners[e.Imdb!].Count() != 1 ||
            owners[e.Imdb!].Single() is not { Excluded: false, Trakt: true } row || row.Key != e.Key ||
            e.Key != task.Media.Key && !row.Imdb)) return null;

        // Ask IMDb for the parent of the first, middle and last known
        // episodes. A parent inferred from the title or from one ID is unsafe.
        var samples = new List<WatchEditionSlot>();
        string? alternate = null;
        foreach (var ep in Sample(local, task.Media.Key))
        {
            var item = await session.DetailAsync(RatingSite.Imdb, ep.Imdb!);
            if (item is not { Kind: "episode", Watched: true, Parent: string parent, Season: > 0, Episode: > 0 } ||
                item.Id != ep.Imdb || parent == series || alternate is not null && alternate != parent ||
                !AvailableSeries(data, catalog, journal, parent)) return null;
            alternate = parent;
            samples.Add(new(item.Id, item.Season.Value, item.Episode.Value));
        }
        if (alternate is null) return null;
        var directory = (await session.EpisodesAsync(alternate)).OrderBy(t => t.Season).ThenBy(t => t.Episode).ToArray();
        if (directory.Length != local.Length || directory.Any(t => t.Season is not > 0 || t.Episode is not > 0)) return null;
        int index = Array.FindIndex(local, e => e.Key == task.Media.Key);
        var target = directory[index];
        if (data.Imdb.ContainsKey(target.Id) || owners.Contains(target.Id)) return null;
        var evidence = new WatchEditionEvidence(series, Digest(data, local), originalIds,
            directory.Select(t => new WatchEditionSlot(t.Id, t.Season!.Value, t.Episode!.Value)).ToArray(), samples.ToArray());
        var link = new EpisodeMatch(alternate, target, true)
        {
            Replaces = task.Id, Edition = evidence,
            ReviewEvidence = $"抽查的 3 集均属 {alternate}，{local.Length - 1}/{local.Length} 个编号吻合，唯一缺集为正片第 {index + 1} 集"
        };
        return WatchEpisodeRepair.Valid(data, catalog, task.Media.Key, link, task.Media, journal) ? link : null;
    }

    private static IEnumerable<Media> Sample(Media[] local, string key)
    {
        var known = local.Where(e => e.Key != key).ToArray();
        yield return known[0];
        var middle = local[(local.Length - 1) / 2];
        yield return middle.Key == key ? known[known.Length / 2] : middle;
        yield return known[^1];
    }

    private static string Digest(WatchSnapshot data, Media[] local) =>
        WatchAccounts.Hash(data.Accounts.Key + "|" + string.Join("|", local.Select(e =>
            $"{e.ShowId}/{e.Season}/{e.Episode}/{e.Id}/{e.Imdb}")));

    private static bool Blocked(WatchCatalog catalog, WatchJournal? journal, string key) =>
        catalog.IgnoredDrafts.Contains(key) || journal?.Excluded.Contains(key) == true || journal?.Removed.Contains(key) == true;

    private static bool WatchedSeries(WatchSnapshot data, WatchCatalog catalog, WatchJournal? journal, string id) =>
        RatingSites.ImdbTitle(id) is not null && !Blocked(catalog, journal, "I:" + id) &&
        data.Imdb.GetValueOrDefault(id) is { Kind: "series", Watched: true } item && item.Id == id;

    private static bool AvailableSeries(WatchSnapshot data, WatchCatalog catalog, WatchJournal? journal, string id) =>
        WatchedSeries(data, catalog, journal, id) && !catalog.Shows.Values.Any(s => s.Imdb == id) &&
        !data.Trakt.Values.Any(p => p.ShowImdb == id || p.Media.Imdb == id) &&
        !catalog.Titles.Values.Any(m => m.Imdb == id) &&
        !catalog.Confirmed.Values.Any(c => c.WholeSeries == id || c.Media.Imdb == id);

    private static Media[]? Source(WatchSnapshot data, WatchCatalog catalog, Media original, string series,
        string[] originalIds, WatchJournal? journal)
    {
        if (original.ShowId is not int parent || !catalog.Shows.TryGetValue(parent, out var show) ||
            !show.Ended || show.Imdb != series || !WatchedSeries(data, catalog, journal, series) ||
            originalIds.Length == 0 || originalIds.Any(id => RatingSites.ImdbTitle(id) is null) ||
            originalIds.Distinct().Count() != originalIds.Length) return null;
        var seasons = show.Seasons.OrderBy(g => g.Season.Season).ToArray();
        if (seasons.Where((g, n) => g.Season.Season != n + 1 || g.Season.ShowId != parent ||
            !g.Complete(data.At) || Blocked(catalog, journal, g.Season.Key) ||
            g.Episodes.Any(e => e.SeasonId is int sid && sid != g.Season.Id)).Any()) return null;
        var local = seasons.SelectMany(g => g.Episodes.OrderBy(e => e.Episode)).ToArray();
        if (local.Length < 10 || !local.Contains(original) || local.DistinctBy(e => e.Key).Count() != local.Length ||
            local.DistinctBy(e => e.Imdb).Count() != local.Length) return null;
        foreach (var ep in local)
        {
            if (ep.Kind != Kind.Episode || ep.Id <= 0 || ep.Imdb is not string id || RatingSites.ImdbTitle(id) is null ||
                ep.EpisodeType is "special" or "extras" || catalog.Confirmed.ContainsKey(ep.Key) ||
                Blocked(catalog, journal, ep.Key) || Blocked(catalog, journal, "I:" + id) ||
                !data.Trakt.TryGetValue(ep.Key, out var play) || play.ShowImdb != series || play.Media.Key != ep.Key ||
                play.Media.ShowId != parent || play.Media.Season != ep.Season || play.Media.Episode != ep.Episode ||
                play.Media.Imdb != id || ep.Key != original.Key &&
                (data.Imdb.GetValueOrDefault(id) is not { Watched: true, Kind: "episode" } item || item.Id != id)) return null;
        }
        var ids = local.Select(e => e.Imdb!).ToHashSet();
        var keys = local.Select(e => e.Key).ToHashSet();
        if (ids.Overlaps(originalIds) || catalog.Shows.Values.Any(s => s.Imdb is not null && ids.Contains(s.Imdb) ||
            s.Id != parent && s.Seasons.SelectMany(g => g.Episodes).Any(e => keys.Contains(e.Key) || ids.Contains(e.Imdb!))) ||
            data.Trakt.Values.Any(p => !keys.Contains(p.Media.Key) &&
                (ids.Contains(p.Media.Imdb!) || p.ShowImdb == series || p.Media.ShowId == parent)) ||
            catalog.Titles.Values.Any(m => !keys.Contains(m.Key) && ids.Contains(m.Imdb!)) ||
            catalog.Confirmed.Values.Any(c => ids.Contains(c.Media.Imdb!) || ids.Contains(c.WholeSeries!) ||
                c.WholeSeries == series && c.Media.ShowId != parent) ||
            catalog.Repairs.Any(p => p.Key != original.Key &&
                (keys.Contains(p.Key) || ids.Contains(p.Value.Title.Id) || ids.Contains(p.Value.Replaces!)))) return null;
        return local;
    }

    internal static bool Valid(WatchSnapshot data, WatchCatalog catalog, Media original, EpisodeMatch link,
        WatchEditionEvidence proof, WatchJournal? journal)
    {
        if (link.Series == proof.OriginalSeries || !AvailableSeries(data, catalog, journal, link.Series)) return false;
        var local = Source(data, catalog, original, proof.OriginalSeries, proof.OriginalIds, journal);
        var directory = proof.Directory;
        if (local is null || local.Length != directory.Length || proof.SourceDigest != Digest(data, local) ||
            directory.DistinctBy(t => t.Id).Count() != directory.Length ||
            directory.Any(t => RatingSites.ImdbTitle(t.Id) is null || t.Id == link.Replaces ||
                t.Id == link.Series || t.Id == proof.OriginalSeries || Blocked(catalog, journal, "I:" + t.Id))) return false;
        int season = 0, episode = 0;
        foreach (var title in directory)
        {
            if (title.Season == season + 1) { season++; episode = 0; }
            if (season < 1 || title.Season != season || title.Episode != ++episode) return false;
        }
        var byId = directory.ToDictionary(t => t.Id);
        var expected = Sample(local, original.Key).Select(e => e.Imdb!);
        if (!proof.Samples.Select(e => e.Id).SequenceEqual(expected) ||
            proof.Samples.Any(e => byId.GetValueOrDefault(e.Id) != e)) return false;
        var target = directory[Array.FindIndex(local, e => e.Key == original.Key)];
        if (target.Id != link.Title.Id || target.Season != link.Title.Season || target.Episode != link.Title.Episode ||
            proof.OriginalIds.Contains(target.Id) || local.Any(e => e.Imdb == target.Id) ||
            local.Any(e => e.Key != original.Key && !byId.ContainsKey(e.Imdb!))) return false;
        foreach (var item in data.Imdb.Values)
        {
            if (byId.TryGetValue(item.Id, out var slot))
            {
                if (item.Kind != "episode" || !item.Watched || item.Parent is not null && item.Parent != link.Series ||
                    item.Season.HasValue && item.Season != slot.Season ||
                    item.Episode.HasValue && item.Episode != slot.Episode) return false;
            }
            else if (item.Parent == link.Series && item.Season > 0 && item.Episode > 0) return false;
        }
        foreach (var (parent, list) in catalog.EpisodeIds)
            foreach (var t in list.Episodes)
                if (byId.TryGetValue(t.Id, out var slot) && (parent != link.Series ||
                    t.Season != slot.Season || t.Episode != slot.Episode)) return false;
        if (!data.Imdb.TryGetValue(target.Id, out var receipt)) return !data.Ratings.ContainsKey(original.Key);
        return receipt.Id == target.Id && receipt.Parent == link.Series &&
            receipt.Season == target.Season && receipt.Episode == target.Episode;
    }
}
