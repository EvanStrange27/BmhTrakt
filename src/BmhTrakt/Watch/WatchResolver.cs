using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record WatchMappingInput(string Trakt, string Imdb, string Douban);
internal sealed record WatchMapping(WatchBinding Link, WatchShow? Show, WatchTitle? Detail, string Summary);

internal sealed class WatchResolver(IWatchSession client, WatchSnapshot snapshot, WatchCatalog catalog, WatchIndex index)
{
    private static string Num(int id) => id.ToString(CultureInfo.InvariantCulture);
    private readonly Dictionary<RatingSite, string> interruptions = new();
    public IEnumerable<RatingSite> InterruptedSites => interruptions.Keys;
    private CancellationToken cancellation;
    public string? Warning => interruptions.Count == 0 ? null :
        "部分编号未核对，稍后重新扫描。" + string.Join(" ", interruptions.Values);

    public void ReuseDrafts(LocalStore store)
    {
        foreach (var draft in store.ReadDrafts())
        {
            var m = draft.Media;
            if (catalog.Confirmed.ContainsKey(m.Key) || catalog.IgnoredDrafts.Contains(m.Key)) continue;
            var db = RatingSite.Douban.Subject(draft.DoubanUrl);
            var imdb = store.Get("imdb:" + m.Key);
            if (db is null && RatingSites.ImdbTitle(imdb) is null) continue;
            var id = db is null ? null : new Uri(db).Segments[^1].Trim('/');
            if (id is not null && catalog.Confirmed.Values.Any(x => x.Douban == id)) continue;
            if (m.Kind != Kind.Season && RatingSites.ImdbTitle(imdb) is not null) m = m with { Imdb = imdb };
            catalog.Confirmed[m.Key] = new(m, id);
        }
    }

    private async Task<T?> Find<T>(RatingSite site, string key, Func<Task<T?>> fetch) where T : class
    {
        if (interruptions.ContainsKey(site) || catalog.Misses.GetValueOrDefault(key) > snapshot.At) return null;
        T? value;
        try { value = await fetch(); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { value = null; }
        catch (InvalidDataException) { value = null; }
        catch (WatchFailure ex) when (!ex.Halt) { value = null; }
        catch (Exception ex) when (!cancellation.IsCancellationRequested &&
            ex is HttpRequestException or WatchFailure or OperationCanceledException)
        {
            if (ex is WatchFailure && ex.Message.Contains("账号", StringComparison.Ordinal)) throw;
            interruptions[site] = WatchEngine.ErrorText(ex);
            return null;
        }
        if (value is null) catalog.Misses[key] = snapshot.At.AddDays(2);
        else catalog.Misses.Remove(key);
        return value;
    }

    public async Task EnrichAsync(Action<string> progress, Action save, CancellationToken stop)
    {
        cancellation = stop;
        foreach (var old in catalog.Misses.Where(pair => pair.Value <= snapshot.At).ToArray())
            catalog.Misses.Remove(old.Key);
        var ids = new HashSet<string>();
        var shows = new HashSet<string>();
        var known = new HashSet<string>();
        var titles = snapshot.Trakt.Values.Select(p => p.Media).Concat(catalog.Titles.Values)
            .Concat(catalog.Confirmed.Values.Select(link => link.Media)).ToArray();
        foreach (var m in titles)
        {
            if (m.Imdb is not null) known.Add(m.Imdb);
            if (m.ShowId is int id) shows.Add(Num(id));
        }
        foreach (var t in snapshot.Imdb.Values)
        {
            // An IMDb series by itself needs explicit user scope. Fetch its
            // catalogue when a season, episode or manual choice requires it.
            if (t.Kind is "movie" or "episode")
            {
                ids.Add(t.Id);
                if (RatingSites.ImdbTitle(t.Parent) is not null) shows.Add(t.Parent!);
            }
        }
        var manual = catalog.Confirmed.Values.Select(link => link.Douban).OfType<string>().ToHashSet();
        var source = snapshot.Douban.Values.Where(t => !manual.Contains(t.Id)).ToArray();
        int lookups = 0;
        var checkpointAt = Environment.TickCount64;
        void Step(string message)
        {
            stop.ThrowIfCancellationRequested();
            if (++lookups % 20 == 0 && Environment.TickCount64 - checkpointAt > 10000)
            {
                save();
                checkpointAt = Environment.TickCount64;
            }
            progress(message);
        }

        // Resolve unmapped Douban subjects and all potential seasons against the subject page.
        // A regular series identifier on its own never proves which season was watched.
        var entries = source.Where(t => !catalog.Details.ContainsKey(t.Id) &&
            (!index.ByDouban.TryGetValue(t.Id, out var hint) || hint.Season != 0 || t.SeasonNumber().HasValue ||
             snapshot.Imdb.GetValueOrDefault(hint.Imdb)?.Kind == "series")).ToArray();
        for (int n = 0; n < entries.Length; n++)
        {
            var id = entries[n].Id;
            Step($"核对豆瓣条目 {n + 1} / {entries.Length}");
            await LoadDetail(id);
        }
        foreach (var d in source)
        {
            if (catalog.Details.TryGetValue(d.Id, out var info))
            {
                if (info.Other is not string imdb) continue;
                // A Douban season may point to the premiere, not the show.
                // Resolve its external ID to its actual Trakt type first.
                ids.Add(imdb);
            }
            else if (index.ByDouban.TryGetValue(d.Id, out var link)) ids.Add(link.Imdb);
        }

        async Task LoadDetail(string id)
        {
            if (catalog.Details.ContainsKey(id)) return;
            if (await Find(RatingSite.Douban, "D:" + id, () => client.DetailAsync(RatingSite.Douban, id)) is { } info && info.Id == id)
                catalog.Details[id] = info;
        }

        async Task LoadShow(string slug)
        {
            var cached = catalog.Shows.Values.FirstOrDefault(x => x.Imdb == slug || Num(x.Id) == slug);
            if (cached is not null && cached.At > snapshot.At.AddDays(cached.Ended ? -30 : -1)) return;
            var show = await Find(RatingSite.Trakt, "S:" + slug, async () => (WatchShow?)await client.ShowAsync(slug));
            if (show is null) return;
            catalog.Shows[show.Id] = show;
            if (show.Imdb is not null) known.Add(show.Imdb);
            foreach (var ep in show.Seasons.SelectMany(s => s.Episodes))
                if (ep.Imdb is not null) known.Add(ep.Imdb);
        }

        foreach (var cached in catalog.Shows.Values)
        {
            if (cached.Imdb is not null && ids.Contains(cached.Imdb)) shows.Add(Num(cached.Id));
            if (cached.Imdb is not null) known.Add(cached.Imdb);
            foreach (var ep in cached.Seasons.SelectMany(s => s.Episodes))
                if (ep.Imdb is not null) known.Add(ep.Imdb);
        }
        var current = 0;
        foreach (var slug in shows)
        {
            Step($"核对 Trakt 剧集 {++current} / {shows.Count}");
            await LoadShow(slug);
        }
        var needs = ids.Where(id => !known.Contains(id) && RatingSites.ImdbTitle(id) is not null).ToArray();
        for (int n = 0; n < needs.Length; n++)
        {
            var id = needs[n];
            Step($"按 IMDb 编号匹配 Trakt {n + 1} / {needs.Length}");
            if (known.Contains(id)) continue;
            var lookup = await Find(RatingSite.Trakt, "T:" + id, () => client.LookupAsync(id));
            if (lookup?.Title is { } found && found.Imdb == id)
            {
                catalog.Titles[found.Key] = found;
                known.Add(id);
            }
            if (lookup?.ShowId is int showId) await LoadShow(Num(showId));
        }

        var all = snapshot.Trakt.Values.Select(p => p.Media).Concat(catalog.Titles.Values)
            .Where(t => t.Kind == Kind.Movie && t.Imdb is not null && !catalog.Confirmed.ContainsKey(t.Key) &&
                (snapshot.Trakt.ContainsKey(t.Key) || snapshot.Imdb.ContainsKey(t.Imdb!))).ToArray();
        var details = catalog.Details.Values.Select(d => d.Other).OfType<string>().ToHashSet();
        var missing = all.Select(m => m.Imdb!).Distinct().Where(id => !details.Contains(id) &&
            !index.ByImdb.ContainsKey(new(id))).ToArray();
        // The same IMDb series can be used on multiple Douban pages. Verify the
        // episode count and ordinal in the planner, even with an exact ID.
        foreach (var show in catalog.Shows.Values.Where(s => s.Imdb is not null))
        {
            var first = index.ByImdb.GetValueOrDefault(new(show.Imdb!));
            if (first is not null && snapshot.Douban.ContainsKey(first))
            {
                Step("确认豆瓣分季范围…");
                await LoadDetail(first);
            }
            foreach (var group in show.Seasons)
            {
                if (!group.Episodes.Any(e => snapshot.Trakt.ContainsKey(e.Key) ||
                    e.Imdb is not null && snapshot.Imdb.ContainsKey(e.Imdb))) continue;
                var id = index.ByImdb.GetValueOrDefault(new(show.Imdb!, group.Season.Season!.Value)) ??
                    (group.Season.Season == 1 ? first : null);
                if (id is null) continue;
                Step("核对豆瓣季度与正片集数…");
                await LoadDetail(id);
            }
        }
        // Optional reverse searches come after known subject IDs, and stop at
        // the first service interruption rather than retrying every title.
        for (int n = 0; n < missing.Length && !interruptions.ContainsKey(RatingSite.Douban); n++)
        {
            string id = missing[n];
            Step($"反查豆瓣编号 {n + 1} / {missing.Length}");
            if (await Find(RatingSite.Douban, "I:" + id, () => client.SearchAsync(id)) is { } item && item.Other == id)
                catalog.Details[item.Id] = item;
        }
        await EnrichEpisodesAsync(Step);
        if (lookups != 0) save();
    }

    public async Task EnrichEpisodesAsync(Action<string> step)
    {
        // A series ID never implies a watched episode. Only fetch an episode
        // directory for a source that actually needs an episode-level match.
        var neededShows = snapshot.Imdb.Values.Where(t => t.Kind == "episode" && t.Parent is not null)
            .Select(t => t.Parent!).Concat(catalog.Details.Values.Where(t => t.Kind == "series" && t.Other is not null &&
                snapshot.Douban.ContainsKey(t.Id)).Select(t => t.Other!)).ToHashSet();
        var gaps = catalog.Shows.Values.Where(show => RatingSites.ImdbTitle(show.Imdb) is not null &&
            (!catalog.EpisodeIds.TryGetValue(show.Imdb!, out var cached) || cached.At < snapshot.At.AddDays(-7)) &&
            show.Seasons.Any(group => group.Episodes.Any(ep => ep.Imdb is null &&
                (snapshot.Trakt.ContainsKey(ep.Key) || neededShows.Contains(show.Imdb!) ||
                 catalog.Confirmed.ContainsKey(group.Season.Key)))))
            .Select(show => show.Imdb!).Distinct().ToArray();
        for (int n = 0; n < gaps.Length; n++)
        {
            var id = gaps[n];
            if (interruptions.ContainsKey(RatingSite.Imdb)) break;
            step($"交叉核对 IMDb 单集编号 {n + 1} / {gaps.Length}");
            var list = await Find(RatingSite.Imdb, "E:" + id, async () => (ExternalEpisode[]?)await client.EpisodesAsync(id));
            if (list is not null) catalog.EpisodeIds[id] = new(snapshot.At, list);
        }
    }

    internal static (string Slug, int? Season, int? Episode) ParseTrakt(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url) || url.Scheme != "https" ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 || url.IdnHost is not ("trakt.tv" or "app.trakt.tv" or "www.trakt.tv"))
            throw new WatchFailure("请粘贴 Trakt 电影、季度或单集的官方链接。");
        var match = Regex.Match(url.AbsolutePath,
            @"^/(movies|shows)/([A-Za-z0-9-]+)(?:/seasons/([0-9]{1,4})(?:/episodes/([0-9]{1,5}))?)?/?\z");
        if (!match.Success || (match.Groups[1].Value == "movies") == match.Groups[3].Success)
            throw new WatchFailure("剧集必须明确到季度或单集，不能使用整剧链接。");
        return (match.Groups[2].Value, int.TryParse(match.Groups[3].Value, out var season) ? season : null,
            int.TryParse(match.Groups[4].Value, out var ep) ? ep : null);
    }

    private static string? Id(RatingSite site, string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var value = input.Trim();
        if (site == RatingSite.Imdb ? RatingSites.ImdbTitle(value) is not null :
            Regex.IsMatch(value, @"^[1-9][0-9]{0,11}\z")) return value;
        var url = site.Subject(value) ?? throw new WatchFailure("请检查 " + site.Name() + " 的链接或编号。");
        return new Uri(url).Segments[^1].Trim('/');
    }

    public async Task<WatchMapping> MatchAsync(WatchRow row, WatchMappingInput input)
    {
        WatchShow? show = null;
        Media? media = row.Media;
        if (!string.IsNullOrWhiteSpace(input.Trakt))
        {
            var (slug, season, ep) = ParseTrakt(input.Trakt);
            if (season is null) media = await client.MovieAsync(slug);
            else
            {
                show = await client.ShowAsync(slug);
                var group = show.Seasons.SingleOrDefault(s => s.Season.Season == season);
                media = ep is null ? group?.Season : group?.Episodes.SingleOrDefault(x => x.Episode == ep);
            }
        }
        if (media is null) throw new WatchFailure("未找到对应的电影、季度或单集。");
        if (row.Media is not null && row.Key != media.Key)
            throw new WatchFailure("请选择与当前行相同的 Trakt 目标。可在待匹配来源行更正对应关系。");
        if (media.Kind == Kind.Season && show is null && media.ShowId is int showId)
            show = await client.ShowAsync(Num(showId));
        var db = Id(RatingSite.Douban, input.Douban);
        if (row.Key.StartsWith("I:", StringComparison.Ordinal) && media.Kind == Kind.Season)
            db ??= catalog.Confirmed.GetValueOrDefault(media.Key)?.Douban;
        var imdb = Id(RatingSite.Imdb, input.Imdb) ?? (media.Kind == Kind.Season ? show?.Imdb : media.Imdb);
        // A Douban season may list its premiere instead of the series. Only
        // translate this prefilled hint after checking the chosen season's IDs.
        if (row.Key.StartsWith("D:", StringComparison.Ordinal) && media.Kind == Kind.Season &&
            imdb is not null && imdb == row.ImdbId && show?.Imdb is { } seriesId &&
            show.Seasons.Single(s => s.Season.Id == media.Id).Episodes.Any(e => e.Episode == 1 && e.Imdb == imdb))
            imdb = seriesId;
        if (row.Key.StartsWith("I:", StringComparison.Ordinal) && imdb != row.ImdbId ||
            row.Key.StartsWith("D:", StringComparison.Ordinal) && db != row.DoubanId)
            throw new WatchFailure("不能更换待匹配行的来源编号。");
        var kind = media.Kind == Kind.Season ? "series" : media.Kind == Kind.Episode ? "episode" : "movie";
        if (media.Kind == Kind.Episode && db is not null) throw new WatchFailure("豆瓣条目只能对应电影或完整季度。");
        WatchTitle? i = null, d = null;
        if (imdb is not null)
        {
            i = await client.DetailAsync(RatingSite.Imdb, imdb);
            var expected = media.Kind == Kind.Season ? show?.Imdb : media.Imdb;
            if (media.Kind == Kind.Episode && media.ShowId is int parent &&
                (show ?? catalog.Shows.GetValueOrDefault(parent)) is { } series)
            {
                var direct = series.Seasons.SelectMany(s => s.Episodes).FirstOrDefault(e => e.Id == media.Id);
                expected = direct?.Imdb ?? snapshot.Trakt.GetValueOrDefault(media.Key)?.Media.Imdb;
                if (series.Imdb is not null && i?.Parent != series.Imdb)
                    throw new WatchFailure("IMDb 单集所属的剧集与 Trakt 不符。");
            }
            if (i?.Id != imdb || i.Kind != kind || expected is not null && expected != imdb)
                throw new WatchFailure("IMDb 作品类型或剧集编号不匹配。");
        }
        if (db is not null)
        {
            d = await client.DetailAsync(RatingSite.Douban, db);
            if (d?.Id != db || d.Kind != kind) throw new WatchFailure("豆瓣条目类型与 Trakt 不符。");
            if (media.Kind == Kind.Season)
            {
                var group = show?.Seasons.SingleOrDefault(s => s.Season.Id == media.Id);
                if (group is null || d.Count is int count && count != group.Count ||
                    d.SeasonNumber() is int number && number != media.Season)
                    throw new WatchFailure("豆瓣季号或集数与 Trakt 不一致，请核对分季。");
            }
        }
        if (catalog.Confirmed.Values.Any(x => x.Media.Key != media.Key && (db is not null && x.Douban == db ||
                media.Kind != Kind.Season && imdb is not null && x.Media.Imdb == imdb)))
            throw new WatchFailure("该编号已有其他人工匹配，请先解除原匹配。");
        var whole = row.Key.StartsWith("I:", StringComparison.Ordinal) && media.Kind == Kind.Season ? imdb :
            catalog.Confirmed.GetValueOrDefault(media.Key)?.WholeSeries;
        if (media.Kind != Kind.Season) media = media with { Imdb = imdb };
        var summary = $"Trakt　{media.Label}\nIMDb　{i?.Label ?? "未指定"}\n豆瓣　{d?.Label ?? "未指定"}";
        if (whole is not null) summary += "\n将 IMDb 的整剧标记用于补齐此季所有正片。";
        if (d?.Other is string actual && imdb is not null && actual != imdb) summary += "\n注意，豆瓣列出的 IMDb 编号不同。";
        return new(new(media, db, whole), show, d, summary);
    }
}
