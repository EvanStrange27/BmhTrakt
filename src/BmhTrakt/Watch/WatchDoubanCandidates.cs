using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

// A Douban season can be the sole source of new watches only when the subject
// names the exact premiere and the complete season has direct episode IDs.
internal static class WatchDoubanCandidates
{
    public static void Add(WatchView view, List<WatchCandidate> proposals, WatchIndex index)
    {
        var (data, catalog, journal, rows) = view;
        var available = rows.Where(r => !r.Excluded && r.NeedsMatch && r.Key.StartsWith("D:", StringComparison.Ordinal))
            .ToLookup(r => r.DoubanId);
        if (available.Count == 0) return;
        var details = catalog.Details.Values.Where(d => d.Other is not null).ToLookup(d => d.Other!);
        var seasons = catalog.Shows.Values.SelectMany(s => s.Seasons).ToArray();
        var episodes = seasons.SelectMany(g => g.Episodes).ToArray();
        var seasonIds = seasons.ToLookup(g => g.Season.Id);
        var episodeIds = episodes.ToLookup(ep => ep.Id);
        var shows = catalog.Shows.Values.ToLookup(s => s.Imdb);
        var media = episodes.Concat(catalog.Titles.Values).Concat(data.Trakt.Values.Select(p => p.Media))
            .Concat(catalog.Confirmed.Values.Select(c => c.Media)).ToArray();
        var assignments = media.Where(m => m.Imdb is not null).ToLookup(m => m.Imdb!);
        var byKey = media.ToLookup(m => m.Key);
        var directory = catalog.EpisodeIds.SelectMany(p => p.Value.Episodes.Select(t => (Series: p.Key, Title: t))).ToArray();
        var byTitle = directory.ToLookup(p => p.Title.Id);
        var byNumber = directory.ToLookup(p => (p.Series, p.Title.Season, p.Title.Episode));
        var byRow = rows.ToLookup(r => r.Key);
        var claimed = rows.Where(r => r.Media is not null).Select(r => r.DoubanId)
            .Concat(catalog.Confirmed.Values.Select(c => c.Douban)).Concat(proposals.Select(c => c.Link.Douban)).ToHashSet();

        bool Blocked(string key) => journal.Excluded.Contains(key) || catalog.IgnoredDrafts.Contains(key);

        bool ValidEpisode(Media ep, Media season, string series, bool scopeOnly)
        {
            if (ep.Kind != Kind.Episode || ep.Id <= 0 || ep.SeasonId != season.Id || episodeIds[ep.Id].Count() != 1 ||
                ep.Imdb is not { } id || RatingSites.ImdbTitle(id) is null || shows.Contains(id) ||
                Blocked(ep.Key) || Blocked("I:" + id) || catalog.Confirmed.ContainsKey(ep.Key) ||
                assignments[id].Any(m => m.Key != ep.Key) ||
                byKey[ep.Key].Any(m => m.ShowId != season.ShowId || m.Season != season.Season ||
                    m.Episode != ep.Episode || m.Imdb is not null && m.Imdb != id)) return false;
            var listed = byTitle[id];
            if (listed.Count() > 1 || listed.Any(i => i.Series != series || i.Title.Season != ep.Season ||
                i.Title.Episode != ep.Episode) || catalog.EpisodeIds.ContainsKey(series) &&
                (!listed.Any() || byNumber[(series, ep.Season, ep.Episode)].Count() != 1)) return false;
            if (!scopeOnly)
                return !data.Trakt.ContainsKey(ep.Key) && !data.Imdb.ContainsKey(id) && !byRow.Contains(ep.Key) &&
                    !data.Ratings.ContainsKey(ep.Key) && !journal.Removed.Contains("T:" + ep.Key) &&
                    !journal.Removed.Contains("I:" + id);
            return data.Trakt.TryGetValue(ep.Key, out var play) && play.ShowImdb == series && play.Media.Key == ep.Key &&
                data.Imdb.GetValueOrDefault(id) is { Kind: "episode", Watched: true } item && item.Id == id &&
                (item.Parent is null || item.Parent == series) && (item.Season is null || item.Season == ep.Season) &&
                (item.Episode is null || item.Episode == ep.Episode);
        }

        foreach (var show in catalog.Shows.Values)
        {
            if (!show.Ended || show.Imdb is not { } series || RatingSites.ImdbTitle(series) is null ||
                show.Id <= 0 || catalog.Shows.GetValueOrDefault(show.Id) != show || shows[series].Count() != 1 ||
                assignments.Contains(series) || Blocked("I:" + series) ||
                data.Imdb.TryGetValue(series, out var seriesItem) && (seriesItem.Kind != "series" || seriesItem.Id != series)) continue;
            foreach (var group in show.Seasons)
            {
                var season = group.Season;
                if (season.Kind != Kind.Season || season.Id <= 0 || season.ShowId != show.Id || season.Season is not > 0 ||
                    seasonIds[season.Id].Count() != 1 || show.Seasons.Count(s => s.Season.Season == season.Season) != 1 ||
                    Blocked(season.Key) || !group.Complete(data.At)) continue;
                var first = group.Episodes.Single(e => e.Episode == 1);
                if (first.Imdb is not { } premiere) continue;
                var year = first.Aired!.Value.UtcDateTime.Year;
                // A missing count is acceptable only for a non-expanding association:
                // one finished season, a reciprocal series ID and every episode
                // already watched independently on both destination platforms.
                var scopeOnly = !details.Contains(premiere);
                if (scopeOnly && (season.Season != 1 || show.Seasons.Length != 1 ||
                    seriesItem is not { Watched: true } || seriesItem.Year != year || season.Year != year)) continue;
                if (!scopeOnly && details[series].Any(d => d.Kind == "series" && d.Count == group.Count &&
                    d.Year == year && (d.SeasonNumber() ?? 1) == season.Season)) continue;
                var anchor = scopeOnly ? series : premiere;
                if (details[anchor].Count() != 1 || details[anchor].First() is not { Kind: "series" } detail ||
                    detail.Year != year || (scopeOnly ? detail.Count is not null : detail.Count != group.Count)) continue;
                var db = detail.Id;
                bool Compatible(WatchTitle item) => item.Id == db && (item.Other is null || item.Other == anchor) &&
                    (item.Count is null || item.Count == group.Count) && (item.Year is null || item.Year == year) &&
                    (item.Season is null || item.Season == season.Season) &&
                    (item.SeasonNumber() is not int n || n == season.Season);
                if (string.IsNullOrEmpty(db) || db.Length > 12 || db[0] == '0' || !db.All(char.IsAsciiDigit) ||
                    claimed.Contains(db) || Blocked("D:" + db) || catalog.Details.GetValueOrDefault(db) != detail ||
                    available[db].Count() != 1 || available[db].First().Key != "D:" + db ||
                    data.Douban.GetValueOrDefault(db) is not { Watched: true, Kind: "entry" or "series" } mark ||
                    !Compatible(detail) || !Compatible(mark)) continue;
                var link = new WatchLink(anchor);
                if ((scopeOnly || index.ByDouban.ContainsKey(db)) && index.ByDouban.GetValueOrDefault(db) != link ||
                    (scopeOnly || index.ByImdb.ContainsKey(link)) && index.ByImdb.GetValueOrDefault(link) != db ||
                    !group.Episodes.All(e => ValidEpisode(e, season, series, scopeOnly))) continue;

                int pos = proposals.FindIndex(c => c.Key == season.Key);
                var current = catalog.Confirmed.GetValueOrDefault(season.Key);
                if (scopeOnly)
                {
                    var previous = pos >= 0 ? proposals[pos].Link : current;
                    if (previous is not { Douban: null, VerifyEpisodes: false } || previous.Media != season ||
                        previous.WholeSeries != series ||
                        byRow[season.Key].Count() != 1 || byRow[season.Key].First() is not
                            { Trakt: true, Imdb: true, Excluded: false, DoubanId: null }) continue;
                    var candidate = new WatchCandidate(season.Key, previous with { Douban = db, ScopeOnly = true },
                        $"豆瓣 {db} 与 IMDb {series} 双向对应，{year} 年首播，仅一季，豆瓣未列集数。" +
                        $"Trakt 和 IMDb 均已看 {group.Count} 集。仅关联本季评分，不新增已看。");
                    if (pos < 0) proposals.Add(candidate);
                    else proposals[pos] = candidate;
                }
                else
                {
                    if (pos >= 0 || current is not null || byRow.Contains(season.Key)) continue;
                    proposals.Add(new(season.Key, new WatchBinding(season, db, VerifyEpisodes: true),
                        $"豆瓣 {db} 已看，对应 {series} 第 {season.Season} 季，首集 {premiere}、首播年 {year}、" +
                        $"正片 {group.Count} 集一致。确认匹配后可向 Trakt 和 IMDb 各补 {group.Count} 集已看，需另行确认写入。"));
                }
                claimed.Add(db);
            }
        }
    }
}
