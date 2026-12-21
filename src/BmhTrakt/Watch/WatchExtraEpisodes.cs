using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

// A same-day release can defeat unique-date matching. Only propose new IMDb
// watches, never reverse links, votes, replacements or inferred Trakt plays.
internal static class WatchExtraEpisodes
{
    public static IEnumerable<(Media Media, ExternalEpisode Title, string Series, string? Evidence)> Match(
        WatchSnapshot snapshot, WatchCatalog catalog, WatchJournal journal, Dictionary<string, Media> media)
    {
        var assigned = media.Values.Where(m => m.Imdb is not null).ToLookup(m => m.Imdb!);
        var directories = catalog.EpisodeIds.Values.SelectMany(d => d.Episodes).ToLookup(t => t.Id);
        var sources = catalog.Shows.Values.SelectMany(s => s.Seasons).SelectMany(s => s.Episodes).ToLookup(e => e.Id);
        foreach (var shows in catalog.Shows.Values.Where(s => s.Imdb is not null).GroupBy(s => s.Imdb!))
        {
            var series = shows.Key;
            if (shows.Count() != 1 || RatingSites.ImdbTitle(series) is null || journal.Excluded.Contains("I:" + series) ||
                snapshot.Imdb.GetValueOrDefault(series) is not { Kind: "series", Watched: true } ||
                !catalog.EpisodeIds.TryGetValue(series, out var list) || list.At < snapshot.At.AddDays(-8)) continue;
            var show = shows.Single();
            var bySeason = list.Episodes.ToLookup(e => e.Season);
            var reserved = new HashSet<string>();
            foreach (var group in show.Seasons)
            {
                var season = group.Season;
                if (season.Season is not int n || n <= 0 || season.ShowId != show.Id ||
                    show.Seasons.Count(s => s.Season.Season == n) != 1 || journal.Excluded.Contains(season.Key) ||
                    !group.Complete(snapshot.At) || !(show.Ended || show.Seasons.Any(s => s.Season.Season > n) ||
                        group.Episodes.Any(e => e.Episode == group.Count && e.IsFinale))) continue;
                var remote = bySeason[n].OrderBy(t => t.Episode).ToArray();
                if (remote.Length != group.Count || remote.Where((t, i) => t.Episode != i + 1).Any()) continue;
                bool Consistent(Media ep)
                {
                    var target = remote[ep.Episode!.Value - 1];
                    return ep.Kind == Kind.Episode && ep.Id > 0 && sources[ep.Id].Count() == 1 &&
                        !journal.Excluded.Contains(ep.Key) && !journal.Excluded.Contains("I:" + target.Id) &&
                        snapshot.Trakt.TryGetValue(ep.Key, out var play) && play.ShowImdb == series &&
                        play.Media.Key == ep.Key && play.Media.ShowId == show.Id &&
                        play.Media.Season == n && play.Media.Episode == ep.Episode &&
                        (play.Media.Imdb is null || play.Media.Imdb == target.Id) &&
                        (media[ep.Key].Imdb is null || media[ep.Key].Imdb == target.Id) &&
                        RatingSites.ImdbTitle(target.Id) is not null && directories[target.Id].Count() == 1 &&
                        !assigned[target.Id].Any(other => other.Key != ep.Key);
                }
                if (!group.Episodes.All(Consistent)) continue;
                foreach (var ep in group.Episodes)
                {
                    var target = remote[ep.Episode!.Value - 1];
                    if (media[ep.Key].Imdb is not null || catalog.Confirmed.ContainsKey(ep.Key) ||
                        catalog.IgnoredDrafts.Contains(ep.Key) || snapshot.Ratings.ContainsKey(ep.Key) ||
                        target.Date is not { } date ||
                        Math.Abs(date.DayNumber - DateOnly.FromDateTime(ep.Aired!.Value.UtcDateTime).DayNumber) > 1)
                        continue;
                    // Keep the proven link after a successful receipt, but
                    // never let an incompatible observation create a new task.
                    if (snapshot.Imdb.TryGetValue(target.Id, out var watched) &&
                        (watched.Id != target.Id || watched.Kind != "episode" || !watched.Watched ||
                         watched.Rating.HasValue || watched.Parent != series || watched.Season != n ||
                         watched.Episode != ep.Episode)) continue;
                    reserved.Add(ep.Key);
                    reserved.Add(target.Id);
                    yield return (media[ep.Key], target, series, null);
                }
            }
            // Existing assignments and v1.6 position matches always win. Freeze
            // proposals before yielding: the caller updates media after each
            // yield and a proposal must never become evidence for another.
            if (show.At < snapshot.At.AddDays(show.Ended ? -30 : -8) || snapshot.Imdb[series].Id != series ||
                show.Seasons.Length == 0 || show.Seasons.Any(g => g.Season.Year is int year &&
                    snapshot.Imdb[series].Year is int other && year != other)) continue;
            bool Played(Media ep) => ep.Kind == Kind.Episode && ep.Id > 0 && ep.ShowId == show.Id &&
                ep.Season > 0 && ep.Episode > 0 && sources[ep.Id].Count() == 1 && ep.Aired <= snapshot.At &&
                ep.EpisodeType is not ("special" or "extras") && !journal.Excluded.Contains(ep.Key) &&
                !catalog.Confirmed.ContainsKey(ep.Key) && !catalog.IgnoredDrafts.Contains(ep.Key) &&
                snapshot.Trakt.TryGetValue(ep.Key, out var play) &&
                play.ShowImdb == series && play.Media.Key == ep.Key && play.Media.ShowId == ep.ShowId &&
                play.Media.Season == ep.Season && play.Media.Episode == ep.Episode;
            bool Compatible(Media ep, ExternalEpisode t) =>
                RatingSites.ImdbTitle(t.Id) is not null && directories[t.Id].Count() == 1 &&
                !journal.Excluded.Contains("I:" + t.Id) && !journal.Removed.Contains("I:" + t.Id) &&
                !assigned[t.Id].Any(m => m.Key != ep.Key) &&
                (media[ep.Key].Imdb is not string id || id == t.Id) &&
                (snapshot.Trakt[ep.Key].Media.Imdb is not string playId || playId == t.Id) &&
                (ep.Imdb is null || ep.Imdb == t.Id) &&
                (!snapshot.Imdb.TryGetValue(t.Id, out var seen) || seen.Id == t.Id && seen.Kind == "episode" &&
                    seen.Watched && (seen.Parent == series && seen.Season == t.Season && seen.Episode == t.Episode ||
                    // Older receipts for direct IDs have no position. The
                    // directory and the direct Trakt ID supply that evidence.
                    ep.Imdb == t.Id && seen is { Parent: null, Season: null, Episode: null }));
            var proposals = Propose(show, list.Episodes, snapshot.At, media, Played, Compatible,
                key => !journal.Excluded.Contains(key) && !catalog.IgnoredDrafts.Contains(key))
                .Where(p => media[p.Ep.Key].Imdb is null && !reserved.Contains(p.Ep.Key) && !reserved.Contains(p.Title.Id) &&
                    !snapshot.Ratings.ContainsKey(p.Ep.Key) &&
                    snapshot.Imdb.GetValueOrDefault(p.Title.Id)?.Rating is null).ToArray();
            var left = proposals.ToLookup(p => p.Ep.Key);
            var right = proposals.ToLookup(p => p.Title.Id);
            foreach (var p in proposals)
                if (left[p.Ep.Key].Count() == 1 && right[p.Title.Id].Count() == 1)
                    yield return (media[p.Ep.Key], p.Title, series, p.Reason);
        }
    }

    private sealed record Proposal(Media Ep, ExternalEpisode Title, string Reason);
    private static int Day(Media ep) => DateOnly.FromDateTime(ep.Aired!.Value.UtcDateTime).DayNumber;

    private static IEnumerable<Proposal> Propose(WatchShow show, ExternalEpisode[] titles, DateTimeOffset now,
        Dictionary<string, Media> media, Func<Media, bool> played, Func<Media, ExternalEpisode, bool> compatible,
        Func<string, bool> available)
    {
        var seasons = show.Seasons.OrderBy(g => g.Season.Season).ToArray();
        if (seasons.Where((g, n) => g.Season.Season != n + 1 || g.Season.ShowId != show.Id ||
            g.Episodes.Any(e => e.SeasonId is int id && id != g.Season.Id)).Any()) yield break;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var bySeason = titles.ToLookup(t => t.Season);
        foreach (var group in seasons)
        {
            int n = group.Season.Season!.Value;
            if (!available(group.Season.Key) || !group.Complete(now) || !group.Episodes.All(played) ||
                !(show.Ended || n < seasons.Length || group.Episodes.Any(e => e.Episode == group.Count && e.IsFinale))) continue;
            var local = group.Episodes.OrderBy(e => e.Episode).ToArray();
            var remote = bySeason[n].OrderBy(t => t.Episode).ToArray();
            if (remote.Length == 0 || remote[0].Episode != 1 || remote[0].Date is not { } premiere ||
                Math.Abs(premiere.DayNumber - Day(local[0])) > 1) continue;
            if (titles.Length == 1 && n == 1 && local.Length > 1 && show.Ended && seasons.Length == 1 &&
                premiere.DayNumber == Day(local[0]) && local.Count(e => Day(e) == premiere.DayNumber) == 1 &&
                compatible(local[0], remote[0]))
                yield return new(local[0], remote[0], "同一剧集的首集编号与唯一首播日相同");

            // This proves coverage of a complete set of watches, not that
            // different broadcasters released every episode on the same day.
            var lastYear = local.Max(e => e.Aired!.Value.UtcDateTime.Year);
            if (remote.Length != group.Count || remote.Where((t, i) => t.Episode != i + 1 ||
                !compatible(local[i], t) || t.Date > today || t.Date is { } date &&
                (date.DayNumber < Day(local[0]) - 1 || date.Year > lastYear)).Any()) continue;
            for (int i = 0; i < local.Length; i++)
                if (remote[i].Date is not { } date || Math.Abs(date.DayNumber - Day(local[i])) > 1)
                    yield return new(local[i], remote[i], $"Trakt 全季已看，首集首播日相符，两站正片均为 1–{group.Count} 集");
        }

        // Flattened IMDb numbering is only considered when every Trakt
        // season has a complete, independently watched set of aired episodes.
        if (!show.Ended || seasons.Length < 2 || seasons.Any(g => !available(g.Season.Key) || g.Count <= 0 ||
            g.Episodes.Length != g.Count || g.Episodes.Any(e => e.Season != g.Season.Season || !played(e)))) yield break;
        var all = seasons.SelectMany(g => g.Episodes.OrderBy(e => e.Episode)).ToArray();
        var regular = titles.Where(t => t.Season > 0 && t.Episode > 0).ToArray();
        if (regular.Length == 0 || regular.Any(t => t.Season != 1) ||
            regular.DistinctBy(t => t.Episode).Count() != regular.Length ||
            regular.DistinctBy(t => t.Id).Count() != regular.Length) yield break;
        var byId = regular.ToDictionary(t => t.Id);
        var byNumber = regular.ToDictionary(t => t.Episode!.Value);
        var anchors = new Dictionary<string, ExternalEpisode>();
        foreach (var ep in all)
        {
            if (media[ep.Key].Imdb is not { } id) continue;
            if (!byId.TryGetValue(id, out var t) || !compatible(ep, t)) yield break;
            anchors[ep.Key] = t;
        }
        if (anchors.Count < 3) yield break;
        if (all.Length == regular.Length && !all.Where((ep, i) => ep.Episode != i + 1 ||
            !byNumber.TryGetValue(i + 1, out var t) || !compatible(ep, t)).Any() &&
            anchors.ContainsKey(all[0].Key) && anchors.ContainsKey(all[^1].Key))
        {
            foreach (var ep in all)
            {
                var t = byNumber[ep.Episode!.Value];
                if (t.Date is { } date && date <= today && Math.Abs(date.DayNumber - Day(ep)) <= 1)
                    yield return new(ep, t, $"全剧已看，两站连续编号 1–{all.Length}，首尾与首播日相符");
            }
            yield break;
        }
        if (seasons.Any(g => !g.Complete(now))) yield break;
        // Calibrate the day difference exclusively from IDs supplied directly
        // by Trakt. An observed IMDb watch cannot establish a new date rule.
        var direct = all.Where(e => e.Imdb is not null && anchors.ContainsKey(e.Key)).ToArray();
        if (direct.Length < 3) yield break;
        var lags = direct.Select(e => anchors[e.Key].Date?.DayNumber - Day(e)).Distinct().ToArray();
        if (lags.Length != 1 || lags[0] is not int lag || Math.Abs(lag) > 1) yield break;
        var localDates = all.ToLookup(Day);
        var remoteDates = titles.Where(t => t.Date.HasValue).ToLookup(t => t.Date!.Value.DayNumber);
        foreach (var group in seasons)
        {
            var local = group.Episodes.OrderBy(e => e.Episode).ToArray();
            var fixedPoints = local.Where(e => anchors.ContainsKey(e.Key)).ToArray();
            if (fixedPoints.Length > 0)
            {
                var offsets = fixedPoints.Select(e => anchors[e.Key].Episode!.Value - e.Episode!.Value).Distinct().ToArray();
                if (fixedPoints.Length < 3 || offsets.Length != 1) continue;
                foreach (var ep in local.Where(e => e.Episode > fixedPoints[0].Episode && e.Episode < fixedPoints[^1].Episode))
                    if (byNumber.TryGetValue(ep.Episode!.Value + offsets[0], out var t) && compatible(ep, t) &&
                        t.Date <= today && t.Date?.DayNumber == Day(ep) + lag)
                        yield return new(ep, t, $"前后已有编号，季内 {fixedPoints.Length} 个编号差一致，首播日差相符");
                continue;
            }
            // Daily shows can have two plausible dates inside a ±1 day
            // window. Use an exact calibrated day in both directions, bound
            // the range by prior links and require a long uninterrupted run.
            int before = all.Where(e => e.Season < group.Season.Season && anchors.ContainsKey(e.Key))
                .Select(e => anchors[e.Key].Episode!.Value).DefaultIfEmpty(0).Max();
            int after = all.Where(e => e.Season > group.Season.Season && anchors.ContainsKey(e.Key))
                .Select(e => anchors[e.Key].Episode!.Value).DefaultIfEmpty(0).Min();
            if (before == 0 || after <= before) continue;
            var pairs = new List<(Media Ep, ExternalEpisode Title)>();
            foreach (var ep in local)
            {
                var possible = remoteDates[Day(ep) + lag];
                if (localDates[Day(ep)].Count() != 1 || possible.Count() != 1) continue;
                var t = possible.First();
                if (t.Season == 1 && t.Episode > before && t.Episode < after && t.Date <= today && compatible(ep, t))
                    pairs.Add((ep, t));
            }
            foreach (var offset in pairs.GroupBy(p => p.Title.Episode - p.Ep.Episode))
            {
                // The same offset must cover at least three quarters of the
                // entire season and four fifths of the unique dated pairs.
                if (offset.Count() * 4 < local.Length * 3 || offset.Count() * 5 < pairs.Count * 4) continue;
                var run = offset.ToArray();
                for (int i = 0; i < run.Length; i++)
                {
                    int start = i;
                    while (i + 1 < run.Length && run[i + 1].Ep.Episode == run[i].Ep.Episode + 1 &&
                        run[i + 1].Title.Date > run[i].Title.Date) i++;
                    int length = i - start + 1;
                    if (length < 5) continue;
                    for (int j = start; j <= i; j++)
                        yield return new(run[j].Ep, run[j].Title, $"连续 {length} 集编号差相同，首播日差唯一且符合已有编号");
                }
            }
        }
    }
}
