using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace BmhTrakt;

// These are hints for manual review, not verified WatchCandidates. In particular,
// an episode number or a translated title alone must never authorize a write.
internal sealed record WatchSuggestions(RatingSite Site, string Query, TraktSearch Source, MatchChoice[] Local)
{
    public static bool CanEdit(WatchView view, WatchRow row, RatingSite site) => site switch
    {
        RatingSite.Trakt => row.Media is null,
        RatingSite.Imdb => !row.Key.StartsWith("I:", StringComparison.Ordinal),
        RatingSite.Douban => !row.Key.StartsWith("D:", StringComparison.Ordinal) && row.Media?.Kind != Kind.Episode &&
            !(row.Media is null && row.ImdbId is string id && view.Snapshot.Imdb.GetValueOrDefault(id)?.Kind == "episode"),
        _ => false
    };

    public static MatchChoice[] ForRating(WatchView? view, Media media, RatingSite site)
    {
        if (view is null || view.Rows.FirstOrDefault(r => r.Key == media.Key) is not
            { Excluded: false, MatchDeleted: false, Review: false } row) return [];
        var target = site == RatingSite.Imdb ? RatingSites.ImdbTitle(row.ImdbId) :
            site.Subject($"https://movie.douban.com/subject/{row.DoubanId}/");
        if (target is not null)
            return [new(target, row.Title, "跨平台预览 · " + (site == RatingSite.Imdb ? row.ImdbId : row.DoubanId))];
        return For(view, row, site).Local;
    }

    public static WatchSuggestions For(WatchView view, WatchRow row, RatingSite site)
    {
        var (snapshot, catalog, _, _) = view;
        var media = row.Media;
        var origin = row.Key.StartsWith("D:", StringComparison.Ordinal)
            ? catalog.Details.GetValueOrDefault(row.DoubanId!) ?? snapshot.Douban.GetValueOrDefault(row.DoubanId!)
            : row.ImdbId is string id ? snapshot.Imdb.GetValueOrDefault(id) : null;
        var kind = media?.Kind ?? (origin?.Kind switch
        {
            "movie" => Kind.Movie, "series" => Kind.Season, "episode" => Kind.Episode, _ => (Kind?)null
        });
        var source = new TraktSearch(kind, media?.Year ?? origin?.Year,
            media?.Season ?? origin?.Season ?? origin?.SeasonNumber(), media?.Episode ?? origin?.Episode);
        var title = media?.Title ?? origin?.Show ?? origin?.Original ?? origin?.Title ?? row.Title;
        if (site == RatingSite.Trakt && kind != Kind.Movie)
            title = Regex.Replace(title, @"\s*(第\s*[零一二两三四五六七八九十百0-9]+\s*季|Season\s+[0-9]+)\s*$", "",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();
        var query = site switch
        {
            RatingSite.Trakt => title,
            RatingSite.Imdb when kind == Kind.Season => title,
            _ => media?.RatingSearch() ?? title
        };
        var choices = site switch
        {
            RatingSite.Trakt => Trakt(view, row, source, title),
            RatingSite.Imdb when media?.Kind == Kind.Episode => Episodes(view, media),
            _ => Subjects(view, row, site, source, title)
        };
        return new(site, query, source, choices.DistinctBy(c => c.Target).Take(50).ToArray());
    }

    private static IEnumerable<MatchChoice> Trakt(WatchView view, WatchRow row, TraktSearch source, string title)
    {
        var (snapshot, catalog, journal, _) = view;
        var key = RecentItem.Normalize(title);
        bool SameTitle(string name) => key.Length > 0 && RecentItem.Normalize(name) == key;
        bool SameId(string? id) => id is not null && id == row.ImdbId;
        if (source.Kind is null or Kind.Movie)
        {
            var movies = catalog.Titles.Values.Concat(snapshot.Trakt.Values.Select(p => p.Media))
                .Where(m => m.Kind == Kind.Movie && !journal.Excluded.Contains(m.Key) &&
                    (SameId(m.Imdb) || SameTitle(m.Title) && (row.ImdbId is null || m.Imdb is null)))
                .OrderByDescending(m => SameId(m.Imdb)).ThenByDescending(m => m.Year == source.Year);
            foreach (var movie in movies) yield return TraktSearch.Movie(movie.Id, movie.Title, movie.Year);
        }
        if (source.Kind == Kind.Movie) yield break;
        var parent = row.ImdbId is string id ? snapshot.Imdb.GetValueOrDefault(id)?.Parent : null;
        foreach (var show in catalog.Shows.Values)
        {
            bool sameShow = SameId(show.Imdb) || parent is not null && parent == show.Imdb;
            bool sameTitle = SameTitle(show.Title);
            foreach (var group in show.Seasons)
            {
                var season = group.Season;
                if (journal.Excluded.Contains(season.Key)) continue;
                if (source.Kind == Kind.Episode)
                {
                    foreach (var ep in group.Episodes.Where(ep => ep.Episode > 0 && !journal.Excluded.Contains(ep.Key) &&
                        (SameId(ep.Imdb) || (sameShow || sameTitle) && ep.Imdb is null &&
                            source.Season == ep.Season && source.Episode == ep.Episode)))
                        yield return (source with { Episode = ep.Episode }).Show(show.Id, show.Title, ep.Year, ep.Season);
                    continue;
                }
                if (!sameShow && !sameTitle && !group.Episodes.Any(e => e.Episode == 1 && SameId(e.Imdb))) continue;
                if (source.Season.HasValue && source.Season != season.Season ||
                    row.Key.StartsWith("I:", StringComparison.Ordinal) &&
                    catalog.Confirmed.GetValueOrDefault(season.Key)?.WholeSeries == row.ImdbId) continue;
                yield return source.Show(show.Id, show.Title, season.Year, season.Season);
            }
        }
    }

    private static IEnumerable<MatchChoice> Episodes(WatchView view, Media media)
    {
        var (snapshot, catalog, journal, rows) = view;
        var parent = catalog.Shows.GetValueOrDefault(media.ShowId ?? -1)?.Imdb ??
            snapshot.Trakt.GetValueOrDefault(media.Key)?.ShowImdb;
        if (parent is null) yield break;
        var used = rows.Where(r => r.Media?.Kind == Kind.Episode && r.Key != media.Key)
            .Select(r => r.ImdbId).ToHashSet();
        var date = media.Aired is { } aired ? DateOnly.FromDateTime(aired.UtcDateTime) : (DateOnly?)null;
        bool SameNumber(ExternalEpisode e) => e.Season == media.Season && e.Episode == media.Episode;
        bool NearDate(ExternalEpisode e) => date.HasValue && e.Date.HasValue &&
            Math.Abs(date.Value.DayNumber - e.Date.Value.DayNumber) <= 1;
        var directory = catalog.EpisodeIds.GetValueOrDefault(parent)?.Episodes ?? [];
        var history = snapshot.Imdb.Values.Where(i => i.Kind == "episode" && i.Parent == parent)
            .Select(i => new ExternalEpisode(i.Id, i.Season, i.Episode, null));
        foreach (var ep in directory.Concat(history).DistinctBy(e => e.Id)
            .Where(e => e.Season > 0 && e.Episode > 0 && !used.Contains(e.Id) && !journal.Excluded.Contains("I:" + e.Id) &&
                (SameNumber(e) || NearDate(e))).OrderByDescending(SameNumber).ThenByDescending(NearDate))
        {
            if (RatingSites.ImdbTitle(ep.Id) is not string url) continue;
            var position = $"第 {ep.Season} 季第 {ep.Episode} 集";
            var detail = SameNumber(ep) ? "季集号相同" : "首播日相近，季集号不同";
            if (ep.Date.HasValue) detail += $" · {ep.Date:yyyy-MM-dd}";
            yield return new(url, position, $"{detail} · {ep.Id}");
        }
    }

    private static IEnumerable<MatchChoice> Subjects(WatchView view, WatchRow row, RatingSite site,
        TraktSearch source, string title)
    {
        var (snapshot, catalog, journal, _) = view;
        bool db = site == RatingSite.Douban;
        var entries = db ? catalog.Details.Values.Concat(snapshot.Douban.Values) : snapshot.Imdb.Values;
        var key = RecentItem.Normalize(title);
        var season = source.Season;
        var group = catalog.Shows.GetValueOrDefault(row.Media?.ShowId ?? -1)?.Seasons
            .FirstOrDefault(g => g.Season.Season == season);
        var first = group?.Episodes.FirstOrDefault(e => e.Episode == 1)?.Imdb;
        var expected = source.Kind switch { Kind.Movie => "movie", Kind.Season => "series", _ => null };
        bool Linked(WatchTitle t) => db && t.Other is not null && (t.Other == row.ImdbId || t.Other == first);
        var seasonKey = season.HasValue ? RecentItem.Normalize($"{title} 第{season}季") : null;
        bool SameTitle(WatchTitle t)
        {
            var name = RecentItem.Normalize(t.Title);
            return key.Length > 0 && (name == key || name == seasonKey ||
                t.Original is string original && RecentItem.Normalize(original) == key);
        }
        foreach (var item in entries.DistinctBy(t => t.Id)
            .Where(t => (expected is null || t.Kind == expected || t.Kind == "entry") &&
                (!season.HasValue || t.SeasonNumber() is not int n || n == season) &&
                (group is null || !t.Count.HasValue || group.Count == t.Count) &&
                (Linked(t) || SameTitle(t))).OrderByDescending(Linked).ThenByDescending(t => t.Year == source.Year))
        {
            var url = db ? site.Subject($"https://movie.douban.com/subject/{item.Id}/") : RatingSites.ImdbTitle(item.Id);
            if (url is null || journal.Excluded.Contains((db ? "D:" : "I:") + item.Id)) continue;
            yield return new(url, item.Label, (Linked(item) ? "IMDb 编号对应" : "片名相同") + $" · {item.Id}");
        }
    }
}
