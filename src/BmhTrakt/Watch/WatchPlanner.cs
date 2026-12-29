using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

// IDs join observations, never titles. A movie and an episode are individual
// watches. A season is a projection of a verified set of regular episodes.
internal sealed class WatchPlanner(WatchSnapshot snapshot, WatchCatalog catalog, WatchJournal journal, WatchIndex index)
{
    private readonly Dictionary<string, Media> media = new();
    private readonly Dictionary<string, string> douban = new();
    private readonly Dictionary<string, string> source = new();
    private readonly Dictionary<string, EpisodeMatch> episodeLinks = new();
    private readonly HashSet<string> usedImdb = new();
    private readonly HashSet<string> usedDouban = new();
    private readonly List<WatchRow> rows = new();

    public static WatchView Build(WatchSnapshot snapshot, WatchCatalog catalog, WatchJournal journal, WatchIndex? index = null)
    {
        var planner = new WatchPlanner(snapshot, catalog, journal, index ?? WatchIndex.Instance);
        planner.Join();
        planner.Seasons();
        planner.Individual();
        planner.Unmatched();
        var sorted = planner.rows.OrderByDescending(row => row.Failed).ThenByDescending(row => row.Deferred)
            .ThenByDescending(row => row.Pending)
            .ThenByDescending(row => row.At).ThenBy(row => row.Title, StringComparer.Ordinal).ToArray();
        return new(snapshot, catalog, journal, sorted);
    }

    private void Join()
    {
        foreach (var title in catalog.Titles.Values) media[title.Key] = title;
        foreach (var play in snapshot.Trakt.Values) media[play.Media.Key] = play.Media;
        foreach (var season in catalog.Shows.Values.SelectMany(show => show.Seasons))
        {
            media[season.Season.Key] = season.Season;
            foreach (var ep in season.Episodes)
            {
                if (media.TryGetValue(ep.Key, out var prior) && ep.Imdb is null) media[ep.Key] = ep with { Imdb = prior.Imdb };
                else media[ep.Key] = ep;
            }
        }
        foreach (var link in catalog.Confirmed.Values) media[link.Media.Key] = link.Media;
        foreach (var group in catalog.Shows.Values.Where(s => s.Imdb is not null).GroupBy(s => s.Imdb!))
        {
            if (group.Count() != 1 || !catalog.EpisodeIds.TryGetValue(group.Key, out var list) ||
                list.At < snapshot.At.AddDays(-8)) continue;
            foreach (var (key, link) in WatchEpisodeLinks.Match(group.First(), list.Episodes))
            {
                if (media[key].Imdb is not null || catalog.Confirmed.ContainsKey(key) ||
                    snapshot.Trakt.GetValueOrDefault(key)?.ShowImdb is string parent && parent != group.Key) continue;
                if (snapshot.Imdb.TryGetValue(link.Title.Id, out var watched) &&
                    (watched.Parent != link.Series || watched.Season != link.Title.Season || watched.Episode != link.Title.Episode))
                    continue;
                media[key] = media[key] with { Imdb = link.Title.Id };
                episodeLinks[key] = link;
            }
        }
        foreach (var (key, repair) in catalog.Repairs)
        {
            if (!media.TryGetValue(key, out var original) ||
                !WatchEpisodeRepair.Valid(snapshot, catalog, key, repair, original, journal)) continue;
            media[key] = original with { Imdb = repair.Title.Id };
            episodeLinks[key] = repair;
        }
        foreach (var (ep, title, series, evidence) in WatchExtraEpisodes.Match(snapshot, catalog, journal, media))
        {
            media[ep.Key] = ep with { Imdb = title.Id };
            episodeLinks[ep.Key] = new(series, title, true) { ByPosition = evidence is null, ReviewEvidence = evidence };
        }
        // If a service reuses an ID, do not let a single watch fan out to both works.
        foreach (var group in media.Values.Where(m => m.Imdb is not null && m.Kind != Kind.Season)
                     .GroupBy(m => m.Imdb!).Where(g => g.Count() > 1).ToArray())
        {
            var chosen = group.Where(m => catalog.Confirmed.ContainsKey(m.Key)).ToArray();
            foreach (var m in group)
                if (chosen.Length != 1 || chosen[0] != m)
                {
                    media[m.Key] = m with { Imdb = null };
                    episodeLinks.Remove(m.Key);
                }
        }

        var candidates = new Dictionary<string, string>();
        var byImdb = catalog.Details.Values.Where(item => item.Kind == "movie" && item.Other is not null)
            .GroupBy(item => item.Other!).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var m in media.Values.Where(m => m.Kind == Kind.Movie && m.Imdb is not null))
        {
            string? id = null;
            if (byImdb.TryGetValue(m.Imdb!, out var details))
            {
                if (details.Length == 1) id = details[0].Id;
            }
            else if (index.ByImdb.TryGetValue(new(m.Imdb!), out var hinted) &&
                !catalog.Details.ContainsKey(hinted)) id = hinted;
            if (id is not null) candidates[m.Key] = id;
        }

        foreach (var show in catalog.Shows.Values.Where(show => show.Imdb is not null))
        {
            foreach (var season in show.Seasons)
            {
                // Some Douban season pages cite the premiere's IMDb ID. Only
                // accept a direct first-episode ID plus the ordinal and count.
                var first = season.Episodes.Where(ep => ep.Episode == 1).ToArray();
                var premiere = first.Length == 1 ? first[0].Imdb : null;
                var matches = catalog.Details.Values.Where(item => item.Kind == "series" && item.Other is not null &&
                    item.Count == season.Count && (item.Other == show.Imdb &&
                    (item.SeasonNumber() == season.Season.Season || item.SeasonNumber() is null &&
                     show.Ended && show.Seasons.Length == 1 && season.Season.Season == 1) ||
                    premiere == item.Other && item.SeasonNumber() == season.Season.Season)).ToArray();
                if (matches.Length == 1) candidates[season.Season.Key] = matches[0].Id;
            }
        }
        foreach (var link in catalog.Confirmed.Values.Where(c => c.Douban is not null))
        {
            foreach (var old in candidates.Where(k => k.Value == link.Douban).ToArray()) candidates.Remove(old.Key);
            candidates[link.Media.Key] = link.Douban!;
        }
        foreach (var unique in candidates.GroupBy(c => c.Value).Where(g => g.Count() == 1))
            douban.Add(unique.First().Key, unique.Key);
    }

    private WatchTitle? Imdb(Media m) => m.Imdb is string id && snapshot.Imdb.TryGetValue(id, out var item) &&
        item.Kind == (m.Kind == Kind.Episode ? "episode" : "movie") ? item : null;

    private void Seasons()
    {
        foreach (var show in catalog.Shows.Values)
        foreach (var group in show.Seasons)
        {
            var m = group.Season;
            var db = douban.GetValueOrDefault(m.Key);
            var d = db is null ? null : snapshot.Douban.GetValueOrDefault(db);
            var binding = catalog.Confirmed.GetValueOrDefault(m.Key);
            var whole = binding?.WholeSeries;
            var markedSeries = whole is not null && whole == show.Imdb &&
                snapshot.Imdb.GetValueOrDefault(whole)?.Kind == "series" ? snapshot.Imdb[whole] : null;
            var eps = group.Episodes.Select(e => media[e.Key]).ToArray();
            var complete = group.Complete(snapshot.At) && (show.Ended || show.Seasons.Any(s => s.Season.Season > m.Season)
                || eps.Any(e => e.Episode == group.Count && e.IsFinale));
            var t = complete && eps.All(ep => snapshot.Trakt.ContainsKey(ep.Key));
            var i = complete && eps.All(ep => Imdb(ep) is not null);
            if (d is null && !t && !i && markedSeries is null) continue;
            if (d is not null) usedDouban.Add(d.Id);
            var watch = new List<string>();
            if (t) watch.AddRange(eps.Select(ep => "T:" + ep.Key));
            if (i) watch.AddRange(eps.Select(ep => "I:" + ep.Imdb));
            if (d is not null) watch.Add("D:" + d.Id);
            if (markedSeries is not null) watch.Add("I:" + markedSeries.Id);
            var excluded = journal.Excluded.Contains(m.Key) || db is not null && journal.Excluded.Contains("D:" + db) ||
                markedSeries is not null && journal.Excluded.Contains("I:" + markedSeries.Id);
            var expand = complete && !excluded && binding?.ScopeOnly != true && (d is not null || markedSeries is not null);
            if (expand && binding?.VerifyEpisodes == true)
            {
                // Only reuse the confirmed premiere match while the full set
                // of direct episode IDs remains intact in the local catalogue.
                var first = group.Episodes.Single(ep => ep.Episode == 1);
                expand = d is not null && show.Imdb is not null &&
                    catalog.Details.GetValueOrDefault(d.Id) is { Kind: "series" } detail &&
                    detail.Other == first.Imdb && detail.Count == group.Count &&
                    detail.Year == first.Aired!.Value.UtcDateTime.Year &&
                    group.Episodes.All(ep => RatingSites.ImdbTitle(ep.Imdb) is not null && media[ep.Key].Imdb == ep.Imdb);
                if (expand)
                    foreach (var ep in eps)
                        episodeLinks[ep.Key] = new(show.Imdb!, new(ep.Imdb!, ep.Season, ep.Episode,
                            DateOnly.FromDateTime(ep.Aired!.Value.UtcDateTime)), false)
                            { ReviewEvidence = "豆瓣首集编号、年份与全季集数一致，逐集核验目标编号" };
            }
            if (expand) foreach (var ep in eps) source[ep.Key] = m.Key;
            var times = eps.SelectMany(ep => new[] { snapshot.Trakt.GetValueOrDefault(ep.Key)?.At, Imdb(ep)?.At });
            var at = d?.At ?? markedSeries?.At ?? times.Max();
            var tasks = new List<WatchOperation>();
            var tr = TraktScore(m);
            var rating = SharedRating(tr, null, d?.Rating);
            var origin = $"{db}/{whole}/{m.ShowId}/{m.Season}/{group.Count}";
            if (complete && db is not null && (binding?.VerifyEpisodes != true || expand))
            {
                bool review = !t && i && markedSeries is null && eps.Any(ep => episodeLinks.GetValueOrDefault(ep.Key)?.BySequence == true);
                var expected = catalog.Details.GetValueOrDefault(db)?.Other ?? show.Imdb;
                if (d is not null || binding?.ScopeOnly != true)
                    Add(tasks, m, RatingSite.Douban, db, d is null, at, d?.Rating, rating, origin, expected, group.Count, review);
                if (t && tr is null) Add(tasks, m, RatingSite.Trakt, m.Key, false, at, tr, rating, origin);
            }
            var reason = !complete ? "未确认全季正片已播完，暂不展开" : db is null ? "待匹配豆瓣季度" :
                !excluded && binding?.VerifyEpisodes == true && !expand ? "首集或全季编号已变化，请重新核对" : null;
            var scope = $"{group.Count} 集" + (markedSeries is null ? "" : " · 已确认 IMDb 整剧范围") +
                (expand && (!t || !i) ? " · 缺集列在单集行" : "") +
                (binding?.ScopeOnly == true ? " · 仅核对季度评分" : "");
            Publish(new(m.Key, m.Label, m, show.Imdb, db, t, i, d is not null, at, reason, tasks,
                watch.ToArray(), excluded, null, scope, tr, null, d?.Rating));
        }
    }

    private void Individual()
    {
        foreach (var m in media.Values.Where(m => m.Kind != Kind.Season))
        {
            var t = snapshot.Trakt.GetValueOrDefault(m.Key);
            var i = Imdb(m);
            var db = douban.GetValueOrDefault(m.Key);
            var d = db is null ? null : snapshot.Douban.GetValueOrDefault(db);
            var parent = source.GetValueOrDefault(m.Key);
            if (t is null && i is null && d is null && parent is null) continue;
            var season = parent is null ? null : rows.Find(row => row.Key == parent);
            var watch = new List<string>();
            if (i is not null) { usedImdb.Add(i.Id); watch.Add("I:" + i.Id); }
            if (t is not null) watch.Add("T:" + m.Key);
            if (d is not null) { usedDouban.Add(d.Id); watch.Add("D:" + d.Id); }
            if (season is not null) watch.AddRange(season.Signals.Where(k => k == "D:" + season.DoubanId || k == "I:" + season.ImdbId));
            var at = t?.At ?? Earlier(d?.At, i?.At) ?? season?.At;
            var tr = TraktScore(m);
            var score = episodeLinks.GetValueOrDefault(m.Key)?.Replaces is not null
                ? null : SharedRating(tr, i?.Rating, d?.Rating);
            var tasks = new List<WatchOperation>();
            var origin = $"{m.Imdb}/{db}/{parent}/{season?.DoubanId}";
            bool wrongType = m.Imdb is not null && snapshot.Imdb.ContainsKey(m.Imdb) && i is null;
            string? issue = null;
            if (wrongType) issue = "平台条目类型冲突";
            else
            {
                Add(tasks, m, RatingSite.Trakt, m.Key, t is null, at, tr, score, origin);
                if (RatingSites.ImdbTitle(m.Imdb) is not null)
                    Add(tasks, m, RatingSite.Imdb, m.Imdb!, i is null, at, i?.Rating, score, origin);
                else issue = "待匹配 IMDb";
                if (m.Kind == Kind.Movie)
                {
                    if (db is not null) Add(tasks, m, RatingSite.Douban, db, d is null, at, d?.Rating, score, origin, m.Imdb);
                    else issue = issue is null ? "待匹配豆瓣" : "待匹配 IMDb 和豆瓣";
                }
            }
            var scope = season is null ? null : "来自整季 · " + season.Title;
            if (journal.Options.Ratings && score is null && (tr ?? i?.Rating ?? d?.Rating) is not null)
                scope = "各平台评分不同，保留原评分";
            Publish(new(m.Key, m.Label, m, m.Imdb, db, t is not null, i is not null, d is not null, at,
                issue, tasks, watch.ToArray(), false, null, scope, tr, i?.Rating, d?.Rating, parent));
        }
    }

    private void Unmatched()
    {
        foreach (var item in snapshot.Douban.Values.Where(d => !usedDouban.Contains(d.Id)))
        {
            var imdb = catalog.Details.TryGetValue(item.Id, out var info) ? info.Other : index.ByDouban.GetValueOrDefault(item.Id)?.Imdb;
            Publish(new("D:" + item.Id, item.Label, null, imdb, item.Id, false, false, true, item.At,
                "待匹配 Trakt 电影或季度", [], ["D:" + item.Id], false, null, DoubanRating: item.Rating));
        }
        foreach (var item in snapshot.Imdb.Values.Where(i => !usedImdb.Contains(i.Id)))
        {
            var selected = catalog.Confirmed.Values.Where(link => link.WholeSeries == item.Id)
                .Select(link => link.Media.Season).OfType<int>().Order().ToArray();
            var scope = selected.Length == 0 ? null : $"已选择第 {string.Join("、", selected)} 季，双击可添加其他季度";
            Publish(new("I:" + item.Id, item.Label, null, item.Id, null, false, true, false, item.At,
                scope is not null ? null : item.Kind == "series" ? "整剧已看，请确认具体季度" : "待匹配 Trakt 条目",
                [], ["I:" + item.Id], false, null, Scope: scope, ImdbRating: item.Rating));
        }
    }

    private void Add(List<WatchOperation> tasks, Media m, RatingSite site, string id, bool missing, DateTimeOffset? at,
        int? existing, int? score, string origin, string? expected = null, int? count = null, bool seasonReview = false)
    {
        int? rating = score.HasValue && existing is null ? site.Stars(score.Value) : null;
        if (!missing && !rating.HasValue) return;
        // A manually checked Douban subject may deliberately have a different
        // (or no) external ID. Still check its kind before submitting.
        if (site == RatingSite.Douban && catalog.Confirmed.GetValueOrDefault(m.Key)?.Douban == id)
            expected = null;
        var link = episodeLinks.GetValueOrDefault(m.Key);
        if (site == RatingSite.Trakt && source.ContainsKey(m.Key) && rating is null && link?.ReviewEvidence is null)
            link = null;
        tasks.Add(new(m, site, id, missing, at, rating, site == RatingSite.Douban && journal.Options.Private,
            origin, expected, count, link, seasonReview));
    }

    private void Publish(WatchRow row)
    {
        var signals = row.Signals.ToList();
        if (journal.Options.Ratings)
        {
            if (row.TraktRating.HasValue) signals.Add("RT:" + row.Key);
            if (row.ImdbRating.HasValue) signals.Add("RI:" + row.ImdbId);
            if (row.DoubanRating.HasValue) signals.Add("RD:" + row.DoubanId);
        }
        // A paused target must not obscure a real error on another target for the same work.
        var failed = row.Tasks.Select(task => journal.Errors.GetValueOrDefault(task.Key))
            .OfType<string>().OrderBy(WatchRow.IsDeferred).FirstOrDefault();
        rows.Add(row with
        {
            Excluded = row.Excluded || row.Identities().Any(journal.Excluded.Contains),
            MatchDeleted = row.Issue is not null && journal.DeletedMatches.Contains(row.Key),
            Failure = failed, Signals = signals.ToArray()
        });
    }

    private int? TraktScore(Media m) => snapshot.Ratings.TryGetValue(m.Key, out var vote) ? vote : null;

    private int? SharedRating(int? trakt, int? imdb, int? db)
    {
        if (!journal.Options.Ratings || trakt.HasValue && imdb.HasValue && trakt != imdb) return null;
        int? score = trakt ?? imdb;
        if (db.HasValue && score.HasValue && SyncRules.DoubanStars(score.Value) != db) return null;
        return score ?? db * 2;
    }

    private static DateTimeOffset? Earlier(DateTimeOffset? a, DateTimeOffset? b) => a < b ? a : b ?? a;
}
