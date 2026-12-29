using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

internal sealed record WatchCandidate(string Key, WatchBinding Link, string Evidence);

// A series mark alone proves neither which episodes were watched nor how
// a user would rate an individual season.
internal static class WatchCandidates
{
    public static WatchCandidate[] Build(WatchView view)
    {
        var (data, catalog, journal, rows) = view;
        var byKey = rows.ToLookup(r => r.Key);
        var shows = catalog.Shows.Values.ToLookup(s => s.Imdb);
        var seasons = catalog.Shows.Values.SelectMany(s => s.Seasons).ToArray();
        var seasonIds = seasons.ToLookup(s => s.Season.Id);
        var episodes = seasons.SelectMany(s => s.Episodes).ToArray();
        var episodeIds = episodes.ToLookup(ep => ep.Id);
        var external = episodes.Where(e => e.Imdb is not null).ToLookup(ep => ep.Imdb!);
        var details = catalog.Details.Values.Where(d => d is { Kind: "series", Other: not null, Count: > 0, Year: > 0 })
            .ToLookup(d => d.Other!);
        var claimed = catalog.Confirmed.Values.Select(c => c.Douban).OfType<string>()
            .Concat(rows.Where(r => r.Media is not null).Select(r => r.DoubanId).OfType<string>()).ToHashSet();
        var result = new List<WatchCandidate>();
        // A match justified by the complete set of episode IDs must not
        // authorize a series-level link or transfer ratings between editions.
        var differentEditions = catalog.Repairs.Where(pair =>
            data.Trakt.TryGetValue(pair.Key, out var source) && source.ShowImdb != pair.Value.Series)
            .SelectMany(pair => new[] { data.Trakt[pair.Key].ShowImdb, pair.Value.Series }).ToHashSet();

        WatchRow? Available(string key) => !catalog.IgnoredDrafts.Contains(key) && !journal.Excluded.Contains(key) &&
            byKey[key].Count() == 1 && byKey[key].First() is { Excluded: false, MatchDeleted: false } row ? row : null;

        bool Watched(Media ep, Media season, string series) =>
            ep.Kind == Kind.Episode && ep.Id > 0 && episodeIds[ep.Id].Count() == 1 &&
            (ep.SeasonId is null || ep.SeasonId == season.Id) &&
            Available(ep.Key) is { Trakt: true } && data.Trakt.TryGetValue(ep.Key, out var play) &&
            play.ShowImdb == series && play.Media.Key == ep.Key && play.Media.ShowId == season.ShowId &&
            play.Media.Season == ep.Season && play.Media.Episode == ep.Episode;

        foreach (var show in catalog.Shows.Values)
        {
            if (show.Imdb is not { } series || differentEditions.Contains(series) ||
                RatingSites.ImdbTitle(series) is null || shows[series].Count() != 1 ||
                external.Contains(series) || journal.Excluded.Contains("I:" + series)) continue;
            // A prior review of a different season changes the series row's
            // status. It does not invalidate this season's independent proof.
            var whole = data.Imdb.GetValueOrDefault(series) is { Kind: "series", Watched: true } mark &&
                mark.Id == series && Available("I:" + series) is { Imdb: true };
            foreach (var group in show.Seasons)
            {
                var m = group.Season;
                if (m.Kind != Kind.Season || m.Id <= 0 || m.ShowId != show.Id || m.Season is not > 0 ||
                    seasonIds[m.Id].Count() != 1 || show.Seasons.Count(s => s.Season.Season == m.Season) != 1 ||
                    Available(m.Key) is not { Trakt: true } row || !group.Complete(data.At) ||
                    !group.Episodes.All(ep => Watched(ep, m, series))) continue;
                var current = catalog.Confirmed.GetValueOrDefault(m.Key);
                if (current is not null && (current.Media.ShowId != show.Id || current.Media.Season != m.Season ||
                    current.Media.Key != m.Key || current.WholeSeries is not null && current.WholeSeries != series ||
                    current.Douban is not null && current.Douban != row.DoubanId)) continue;
                var addScope = whole && current?.WholeSeries is null;
                var first = group.Episodes.Single(ep => ep.Episode == 1);
                var year = first.Aired!.Value.UtcDateTime.Year;
                WatchTitle? subject = null;
                if (row.DoubanId is null)
                {
                    // An unnumbered series page may describe the first season.
                    // Require a unique premiere year and length. For later
                    // seasons only a direct premiere ID can supply the ordinal.
                    IEnumerable<WatchTitle> possible = [];
                    if (m.Season == 1 && show.Seasons.Count(s => s.Count == group.Count &&
                        s.Episodes.Any(e => e.Episode == 1 && e.Aired?.UtcDateTime.Year == year)) == 1)
                        possible = details[series];
                    if (first.Imdb is { } premiere && RatingSites.ImdbTitle(premiere) is not null && external[premiere].Count() == 1 &&
                        !shows.Contains(premiere) && Available(first.Key)?.ImdbId == premiere &&
                        (data.Trakt[first.Key].Media.Imdb is not { } id || id == premiere))
                        possible = possible.Concat(details[premiere]);
                    var matches = possible.Where(d => d.Count == group.Count && d.Year == year &&
                        (d.Season is null || d.Season == m.Season) &&
                        (d.SeasonNumber() is not int n || n == m.Season)).ToArray();
                    if (matches.Length == 1 && matches[0] is { } candidate && !claimed.Contains(candidate.Id) &&
                        Available("D:" + candidate.Id) is { NeedsMatch: true } &&
                        data.Douban.GetValueOrDefault(candidate.Id) is { Watched: true } watched &&
                        watched.Kind is not ("movie" or "episode") && watched.Id == candidate.Id &&
                        (watched.Year is null || watched.Year == year) &&
                        (watched.Other is null || watched.Other == candidate.Other) &&
                        (watched.Count is null || watched.Count == group.Count) &&
                        (watched.Season is null || watched.Season == m.Season) &&
                        (watched.SeasonNumber() is not int ordinal || ordinal == m.Season))
                        subject = candidate;
                }
                if (!addScope && subject is null) continue;
                var link = (current ?? new WatchBinding(m, null)) with
                {
                    Douban = subject?.Id ?? row.DoubanId, WholeSeries = addScope ? series : current?.WholeSeries
                };
                var evidence = $"Trakt 第 {m.Season} 季 {group.Count} 集均已看，所属剧集 {series}" +
                    (addScope ? " · IMDb 整剧已看，仅确认本季范围" : "") +
                    (subject is null ? "" : $" · 豆瓣 {subject.Id} 的" +
                        (subject.Other == series ? "剧集编号" : $"首集编号 {subject.Other}") +
                        $"、首播年 {year} 和集数一致");
                result.Add(new(m.Key, link, evidence));
            }
        }
        WatchDoubanCandidates.Add(view, result, WatchIndex.Instance);
        result.RemoveAll(candidate => candidate.Link.Media.ShowId is int id &&
            catalog.Shows.TryGetValue(id, out var show) && differentEditions.Contains(show.Imdb));
        return result.OrderBy(c => c.Key, StringComparer.Ordinal).ToArray();
    }
}
