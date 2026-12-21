using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

internal sealed record ImdbEpisodeList(DateTimeOffset At, ExternalEpisode[] Episodes);
internal sealed record EpisodeMatch(string Series, ExternalEpisode Title, bool BySequence)
{
    public bool ByPosition { get; init; }
    public string? ReviewEvidence { get; init; }
    public string? Replaces { get; init; }
    public WatchEditionEvidence? Edition { get; init; }
    public string Note => $"IMDb 第 {Title.Season} 季第 {Title.Episode} 集" +
        (ReviewEvidence is not null ? $" · {ReviewEvidence}，仅补已看，需手动确认" :
            ByPosition ? " · 全季集数、季集号和首播日对应，需手动确认" :
            BySequence ? " · 连续首播日对应，需手动确认" : " · 季集号与首播日一致");
}

// Some catalogues split the same series differently. Require the same parent ID,
// a one-to-one airing and unique positions. A different numbering scheme also
// needs a run of consecutive airings and always remains subject to manual review.
internal static class WatchEpisodeLinks
{
    private static int? Day(Media ep) => ep.Aired is { } air ? DateOnly.FromDateTime(air.UtcDateTime).DayNumber : null;

    public static Dictionary<string, EpisodeMatch> Match(WatchShow show, ExternalEpisode[] titles)
    {
        var result = new Dictionary<string, EpisodeMatch>();
        if (show.Imdb is not { } series || RatingSites.ImdbTitle(series) is null) return result;
        var local = show.Seasons.SelectMany(s => s.Episodes).Where(ep => ep.ShowId == show.Id).ToArray();
        if (titles.Length == 0 || local.Length == 0) return result;
        var remoteByDay = titles.Where(t => t.Date.HasValue).ToLookup(t => t.Date!.Value.DayNumber);
        var localByDay = local.Where(ep => ep.Aired.HasValue).ToLookup(ep => Day(ep)!.Value);
        var leftPosition = local.ToLookup(e => (e.Season, e.Episode));
        var leftId = local.ToLookup(e => e.Id);
        var rightPosition = titles.ToLookup(e => (e.Season, e.Episode));
        var rightId = titles.ToLookup(e => e.Id);
        var original = local.ToLookup(e => e.Imdb);
        var sizes = titles.Where(e => e.Season > 0).ToLookup(e => e.Season);
        var sameRange = new HashSet<int>();
        foreach (var group in show.Seasons)
        {
            if (group.Season.Season is not int n || n <= 0 || group.Count <= 0 ||
                group.Count != group.Episodes.Length || group.Count != sizes[n].Count()) continue;
            if (group.Episodes.All(ep => ep.Season == n && ep.Episode > 0 && ep.Episode <= group.Count &&
                leftPosition[(n, ep.Episode)].Count() == 1 && rightPosition[(n, ep.Episode)].Count() == 1 &&
                (ep.Imdb is null || ep.Imdb == rightPosition[(n, ep.Episode)].First().Id))) sameRange.Add(n);
        }
        static T? UniqueNear<T>(ILookup<int, T> rows, int day) where T : class
        {
            T? only = null;
            for (int d = day - 1; d <= day + 1; d++)
                foreach (var row in rows[d])
                {
                    if (only is not null) return null;
                    only = row;
                }
            return only;
        }
        var aligned = new Dictionary<(int, int), ExternalEpisode>();
        foreach (var ep in local)
        {
            if (ep.Id <= 0 || leftId[ep.Id].Count() != 1 || ep.Season is not > 0 || ep.Episode is not > 0 || Day(ep) is not int day ||
                leftPosition[(ep.Season, ep.Episode)].Count() != 1) continue;
            var other = UniqueNear(remoteByDay, day);
            if (other is not { Season: > 0, Episode: > 0, Date: { } date } ||
                RatingSites.ImdbTitle(other.Id) is null || rightId[other.Id].Count() != 1 ||
                rightPosition[(other.Season, other.Episode)].Count() != 1 ||
                UniqueNear(localByDay, date.DayNumber) != ep ||
                ep.Imdb is not null && ep.Imdb != other.Id ||
                original[other.Id].Any(known => known.Id != ep.Id)) continue;
            aligned[(ep.Season.Value, ep.Episode.Value)] = other;
        }

        foreach (var ((season, number), other) in aligned)
        {
            var ep = leftPosition[(season, number)].Single();
            if (ep.Imdb is not null) continue;
            bool same = sameRange.Contains(season) && other.Season == season && other.Episode == number;
            bool Neighbor(int delta)
            {
                if (!aligned.TryGetValue((season, number + delta), out var nearby)) return false;
                var previous = delta is -1 or 1 ? other : aligned.GetValueOrDefault((season, number + Math.Sign(delta)));
                if (previous?.Date is not { } date) return false;
                var days = nearby.Date!.Value.DayNumber - date.DayNumber;
                return nearby.Season == other.Season && nearby.Episode == other.Episode + delta &&
                    Math.Sign(days) == Math.Sign(delta);
            }
            if (!same && !(Neighbor(-1) && (Neighbor(-2) || Neighbor(1)) || Neighbor(1) && Neighbor(2))) continue;
            result.Add(ep.Key, new(series, other, !same));
        }
        return result;
    }
}
