using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

// A failed detail lookup can indicate a retired IMDb ID. Only an explicit,
// unsuccessful watch may request a fresh directory. The resulting candidate
// needs its own approval, independent of the approval for the retired ID.
internal static class WatchEpisodeRepair
{
    private const string Missing = "IMDb · 无法取得指定条目的详情，未能核验。";

    public static (WatchOperation Task, string Series)[] Requests(WatchView view)
    {
        var (snapshot, catalog, journal, rows) = view;
        var requests = from row in rows
                       where row.Pending && row.Trakt && !row.Imdb && row.Failure == Missing
                       from task in row.Tasks
                       where task is { Site: RatingSite.Imdb, AddWatch: true, Rating: null, Link: null,
                                 SeasonReview: false, Media.Kind: Kind.Episode } &&
                             task.Media == row.Media && task.Media.Key == row.Key &&
                             task.Id == row.ImdbId && task.Id == task.Media.Imdb &&
                             !journal.Excluded.Contains("Season:" + task.Media.SeasonId) &&
                             journal.Approved.Contains(task.Key) && journal.Errors.GetValueOrDefault(task.Key) == Missing &&
                             !catalog.Repairs.ContainsKey(row.Key) && !snapshot.Ratings.ContainsKey(row.Key)
                       let series = snapshot.Trakt.GetValueOrDefault(row.Key)?.ShowImdb
                       where series is not null && !Blocked(journal, row.Key, series, task.Id) &&
                             Source(snapshot, catalog, task.Media, series) &&
                             rows.Count(r => r.Media is not null && r.ImdbId == task.Id) == 1
                       select (Task: task, Series: series!);
        return requests.GroupBy(r => r.Task.Media.Key).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
    }

    // The service validates the owner, parent and pagination for every page.
    // Never accept a proposed replacement supplied merely as a title or ID.
    public static EpisodeMatch? Resolve(WatchView view, WatchOperation task, string series, ExternalEpisode[] titles)
    {
        if (!Requests(view).Contains((task, series)) || titles.Any(t => t.Id == task.Id) ||
            titles.DistinctBy(t => t.Id).Count() != titles.Length) return null;
        var m = task.Media;
        var matches = titles.Where(t => t.Season == m.Season && t.Episode == m.Episode).ToArray();
        if (matches.Length != 1 || matches[0].Date is not { } date) return null;
        var target = matches[0];
        if (Blocked(view.Journal, m.Key, series, target.Id) || view.Snapshot.Imdb.ContainsKey(target.Id) ||
            view.Rows.Any(r => r.ImdbId == target.Id) ||
            titles.Count(t => t.Date is { } day && Math.Abs(day.DayNumber - Day(m)) <= 1) != 1) return null;
        var link = new EpisodeMatch(series, target, true)
        {
            Replaces = task.Id,
            ReviewEvidence = $"旧编号 {task.Id} 无法核验，{series} 分集目录中季集号和首播日唯一对应 {target.Id}（{date:yyyy-MM-dd}）"
        };
        return Valid(view.Snapshot, view.Catalog, m.Key, link, m) ? link : null;
    }

    // A successful repair no longer has the original queue entry or error.
    // Recheck persisted evidence against the current source and receipt.
    public static bool Valid(WatchSnapshot snapshot, WatchCatalog catalog, string key, EpisodeMatch link, Media original,
        WatchJournal? journal = null)
    {
        if (link.Edition is { } evidence)
            return link.BySequence && !link.ByPosition && !string.IsNullOrWhiteSpace(link.ReviewEvidence) &&
                original.Key == key && original.Imdb == link.Replaces && Source(snapshot, catalog, original, evidence.OriginalSeries) &&
                !OwnedElsewhere(snapshot, catalog, key, link.Title.Id) &&
                WatchEditionRepair.Valid(snapshot, catalog, original, link, evidence, journal);
        var t = link.Title;
        if (!link.BySequence || link.ByPosition || string.IsNullOrWhiteSpace(link.ReviewEvidence) ||
            original.Key != key || link.Replaces is null || original.Imdb != link.Replaces ||
            !Source(snapshot, catalog, original, link.Series) || RatingSites.ImdbTitle(t.Id) is null ||
            t.Id == link.Replaces || t.Id == link.Series || t.Season != original.Season || t.Episode != original.Episode ||
            t.Date is not { } date || Math.Abs(Day(original) - date.DayNumber) > 1 ||
            catalog.Shows[original.ShowId!.Value].Seasons.SelectMany(g => g.Episodes)
                .Count(ep => ep.Aired.HasValue && Math.Abs(Day(ep) - date.DayNumber) <= 1) != 1 ||
            OwnedElsewhere(snapshot, catalog, key, t.Id) ||
            snapshot.Imdb.Values.Any(i => i.Parent == link.Series && i.Season == t.Season &&
                i.Episode == t.Episode && i.Id != t.Id)) return false;
        foreach (var (parent, list) in catalog.EpisodeIds)
        {
            if (parent != link.Series && list.Episodes.Any(e => e.Id == t.Id)) return false;
            if (parent == link.Series && list.Episodes.Any(e => e.Id == link.Replaces ||
                (e.Id == t.Id || e.Season == t.Season && e.Episode == t.Episode) && e != t)) return false;
        }
        if (!snapshot.Imdb.TryGetValue(t.Id, out var receipt)) return !snapshot.Ratings.ContainsKey(key);
        return receipt.Id == t.Id && receipt.Kind == "episode" && receipt.Watched &&
            receipt.Parent == link.Series && receipt.Season == t.Season && receipt.Episode == t.Episode;
    }

    private static int Day(Media ep) => DateOnly.FromDateTime(ep.Aired!.Value.UtcDateTime).DayNumber;

    private static bool Blocked(WatchJournal journal, string key, string series, string id) =>
        journal.Excluded.Contains(key) || journal.Excluded.Contains("I:" + series) ||
        journal.Excluded.Contains("I:" + id) || journal.Removed.Contains("I:" + id);

    private static bool OwnedElsewhere(WatchSnapshot snapshot, WatchCatalog catalog, string key, string id) =>
        catalog.Shows.Values.Any(s => s.Imdb == id || s.Seasons.SelectMany(g => g.Episodes)
            .Any(e => e.Imdb == id && e.Key != key)) ||
        snapshot.Trakt.Values.Any(p => p.Media.Imdb == id && p.Media.Key != key) ||
        catalog.Titles.Values.Any(m => m.Imdb == id && m.Key != key) ||
        catalog.Confirmed.Values.Any(c => c.Media.Imdb == id || c.WholeSeries == id) ||
        catalog.Repairs.Any(p => p.Key != key && (p.Value.Title.Id == id || p.Value.Replaces == id));

    private static bool Source(WatchSnapshot snapshot, WatchCatalog catalog, Media m, string series)
    {
        if (m is not { Kind: Kind.Episode, Id: > 0, ShowId: int parent, Season: > 0, Episode: > 0,
                  Imdb: string old, Aired: { } aired } || aired > snapshot.At ||
            RatingSites.ImdbTitle(old) is null || RatingSites.ImdbTitle(series) is null || old == series ||
            catalog.Confirmed.ContainsKey(m.Key) || catalog.IgnoredDrafts.Contains(m.Key) ||
            snapshot.Imdb.ContainsKey(old) || !snapshot.Trakt.TryGetValue(m.Key, out var play) ||
            play.ShowImdb != series || play.Media.Key != m.Key || play.Media.Imdb != old ||
            play.Media.ShowId != parent || play.Media.Season != m.Season || play.Media.Episode != m.Episode ||
            play.Media.Aired is { } observed && observed != aired ||
            !catalog.Shows.TryGetValue(parent, out var show) || show.Id != parent || show.Imdb != series ||
            catalog.Shows.Values.Count(s => s.Imdb == series) != 1 || OwnedElsewhere(snapshot, catalog, m.Key, old))
            return false;
        var groups = show.Seasons.Where(g => g.Season.Season == m.Season).ToArray();
        if (groups.Length != 1 || groups[0].Season.ShowId != parent ||
            m.SeasonId is int sid && sid != groups[0].Season.Id ||
            groups[0].Episodes.Count(e => e.Episode == m.Episode) != 1 ||
            !groups[0].Episodes.Contains(m)) return false;
        var direct = catalog.Shows.Values.SelectMany(s => s.Seasons).SelectMany(g => g.Episodes)
            .Where(e => e.Key == m.Key).ToArray();
        return direct.Length == 1 && direct[0] == m &&
            !catalog.Titles.Values.Any(t => t.Key == m.Key && t.Imdb is not null && t.Imdb != old);
    }
}
