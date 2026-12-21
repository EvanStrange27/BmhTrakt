using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

// A same-day release can defeat unique-date matching. Only propose new IMDb
// watches, never reverse links, votes, replacements or inferred Trakt plays.
internal static class WatchExtraEpisodes
{
    public static IEnumerable<(Media Media, ExternalEpisode Title, string Series)> Match(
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
                    yield return (media[ep.Key], target, series);
                }
            }
        }
    }
}
