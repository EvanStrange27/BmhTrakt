using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record CatalogResult(IReadOnlyList<ListedItem> Items, Dictionary<int, ShowCatalog> Shows,
    IReadOnlyList<RecentItem> Unmatched);

internal sealed record EpisodeAudience(AudienceScore? Score, string? ImdbId);

internal static class JsonValues
{
    public static JsonElement Prop(this JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
    public static string? Text(this JsonElement node, string key) =>
        node.Prop(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    public static int? Number(this JsonElement node, string key) =>
        node.Prop(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;
    public static IEnumerable<JsonElement> Items(this JsonElement node) =>
        node.ValueKind == JsonValueKind.Array ? node.EnumerateArray() : Array.Empty<JsonElement>();
}

internal sealed partial class TraktClient
{
    private readonly Dictionary<int, (DateTimeOffset Until, ShowCatalog Catalog)> shows = new();

    public async Task<EpisodeAudience> EpisodeAudienceAsync(Media media, CancellationToken stop)
    {
        if (media is not { Kind: Kind.Episode, ShowId: > 0, Season: >= 0, Episode: > 0 })
            throw new InvalidDataException("缺少 Trakt 单集标识。");
        var path = $"shows/{media.ShowId}/seasons/{media.Season}/episodes/{media.Episode}?extended=full";
        var episode = await RequestAsync(path, HttpMethod.Get, null, null, stop);
        var ids = episode.Prop("ids");
        if (ids.Number("trakt") != media.Id || episode.Number("season") != media.Season ||
            episode.Number("number") != media.Episode)
            throw new InvalidDataException("Trakt 返回了其他单集。");
        return new(ReadAudienceScore(episode), ids.Text("imdb"));
    }

    public async Task<AudienceScore?> SeasonAudienceAsync(Media media, CancellationToken stop)
    {
        if (media is not { Kind: Kind.Season, ShowId: > 0, Season: >= 0 })
            throw new InvalidDataException("缺少 Trakt 整季标识。");
        var path = $"shows/{media.ShowId}/seasons/{media.Season}/info?extended=full";
        var season = await RequestAsync(path, HttpMethod.Get, null, null, stop);
        if (season.Prop("ids").Number("trakt") != media.Id || season.Number("number") != media.Season)
            throw new InvalidDataException("Trakt 返回了其他季。");
        return ReadAudienceScore(season);
    }

    public async Task<string?> ShowImdbAsync(int showId, CancellationToken stop)
    {
        var json = await RequestAsync($"shows/{showId}", HttpMethod.Get, null, null, stop);
        var ids = json.Prop("ids");
        return ids.Number("trakt") == showId ? ids.Text("imdb") : null;
    }

    private static AudienceScore? ReadAudienceScore(JsonElement json) => json.Number("votes") switch
    {
        0 => new(null),
        > 0 when json.Prop("rating") is { ValueKind: JsonValueKind.Number } rating &&
            rating.TryGetDecimal(out var value) && value is >= 1 and <= 10 => new(value),
        _ => null
    };

    public async Task<CatalogResult> ResolveAsync(IReadOnlyList<RecentItem> items, CancellationToken stop)
    {
        var aliases = new Dictionary<string, Media?>();
        var listings = new Dictionary<string, ListedItem>();
        var foundShows = new Dictionary<int, ShowCatalog>();
        var unmatched = new List<RecentItem>();
        foreach (var item in items)
        {
            if (!aliases.TryGetValue(item.TitleKey, out var match))
            {
                match = await FindTitleAsync(item, stop);
                aliases[item.TitleKey] = match;
            }
            if (match is null) { unmatched.Add(item); continue; }
            Media? media = match;
            if (item.IsEpisode)
            {
                var catalog = await ShowAsync(match, stop);
                foundShows[match.Id] = catalog;
                var season = item.Season ?? store.GetJson<int?>("season:" + item.Key);
                var candidates = catalog.Episodes.Where(ep => ep.Episode == item.Episode &&
                    (season.HasValue ? ep.Season == season : ep.Season > 0 && ep.Aired <= DateTimeOffset.UtcNow)).ToArray();
                media = candidates.Length == 1 ? candidates[0] : null;
            }
            if (media is null) { unmatched.Add(item); continue; }
            listings.TryAdd(media.Key, new(media, item.Progress));
        }
        return new(listings.Values.ToArray(), foundShows, unmatched);
    }

    private async Task<Media?> FindTitleAsync(RecentItem item, CancellationToken stop)
    {
        var kind = item.IsEpisode ? "show" : "movie";
        var explicitId = store.Get("mapping:" + item.TitleKey);
        if (explicitId is { Length: > 0 } mapped)
        {
            try
            {
                var title = await RequestAsync($"{kind}s/{Escape(mapped)}?extended=full", HttpMethod.Get, null, null, stop);
                return ToTitle(title, item);
            }
            catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
        }
        var cached = store.GetJson<Media>("title:" + item.TitleKey);
        if (cached is not null) return cached;
        var negativeKey = "unmatched:" + item.TitleKey;
        if (store.GetJson<DateTimeOffset>(negativeKey) > DateTimeOffset.UtcNow) return null;
        var results = (await SearchTitlesAsync(kind, item.Title, item.Year, stop)).Items()
            .Select(result => result.Prop(kind)).Where(node => node.Prop("ids").Number("trakt").HasValue)
            .Where(node => !item.Year.HasValue || node.Number("year") == item.Year).ToArray();
        var key = RecentItem.Normalize(item.Title);
        var matches = results.Where(result => result.Text("title") is string title && RecentItem.Normalize(title) == key).ToList();
        if (matches.Count == 0)
        {
            foreach (var candidate in results.Take(5))
            {
                var id = candidate.Prop("ids").Number("trakt");
                var translations = await RequestAsync($"{kind}s/{id}/translations", HttpMethod.Get, null, null, stop);
                if (translations.Items().Any(translation => translation.Text("title") is string title &&
                        RecentItem.Normalize(title) == key))
                    matches.Add(candidate);
            }
        }
        if (matches.Count != 1)
        {
            store.SetJson(negativeKey, DateTimeOffset.UtcNow.AddMinutes(30));
            return null;
        }
        var media = ToTitle(matches[0], item);
        if (media is not null) store.SetJson("title:" + item.TitleKey, media);
        return media;
    }

    private static Media? ToTitle(JsonElement value, RecentItem item) =>
        value.Prop("ids").Number("trakt") is int id
            ? new(item.IsEpisode ? Kind.Episode : Kind.Movie, id, item.Title, value.Number("year"),
                Imdb: value.Prop("ids").Text("imdb"))
            : null;

    private async Task<ShowCatalog> ShowAsync(Media title, CancellationToken stop)
    {
        var now = DateTimeOffset.UtcNow;
        if (shows.TryGetValue(title.Id, out var cached) && cached.Until > now) return cached.Catalog;
        var details = await RequestAsync($"shows/{title.Id}?extended=full", HttpMethod.Get, null, null, stop);
        var status = details.Text("status");
        var seasons = await RequestAsync($"shows/{title.Id}/seasons?extended=full,episodes", HttpMethod.Get, null, null, stop);
        var episodes = new List<Media>();
        foreach (var season in seasons.Items())
        {
            var number = season.Number("number");
            if (number is null) continue;
            var seasonId = season.Prop("ids").Number("trakt");
            var listed = season.Prop("episodes");
            if (listed.ValueKind != JsonValueKind.Array || listed.Items().Any(ep => ep.Prop("first_aired").ValueKind == JsonValueKind.Undefined))
                listed = await RequestAsync($"shows/{title.Id}/seasons/{number}?extended=full", HttpMethod.Get, null, null, stop);
            foreach (var episode in listed.Items())
            {
                var ids = episode.Prop("ids");
                if (ids.Number("trakt") is not int id || episode.Number("number") is not int episodeNumber) continue;
                DateTimeOffset? aired = DateTimeOffset.TryParse(episode.Text("first_aired"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date) ? date : null;
                episodes.Add(new(Kind.Episode, id, title.Title, title.Year, title.Id, number, episodeNumber,
                    ids.Text("imdb"), seasonId, episode.Text("episode_type"), aired));
            }
        }
        if (status is "ended" or "canceled")
        {
            var last = episodes.Where(ep => ep.Season > 0 && ep.Aired <= now).OrderBy(ep => ep.Season).ThenBy(ep => ep.Episode).LastOrDefault();
            if (last is not null) episodes[episodes.IndexOf(last)] = last with { EpisodeType = "series_finale" };
        }
        var catalog = new ShowCatalog(status is "returning series" or "continuing" or "in production" or "upcoming",
            episodes, details.Prop("ids").Text("imdb") ?? title.Imdb);
        shows[title.Id] = (now.AddMinutes(30), catalog);
        return catalog;
    }

    public async Task<int?> DeliverAsync(SyncJob job, CancellationToken stop, Func<bool>? canSend = null)
    {
        var media = job.Media;
        var ids = new { trakt = media.Id };
        string At() => job.At.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        if (job.Action == "watch")
        {
            var past = await AuthedAsync($"sync/history/{media.Plural}/{media.Id}?limit=1", HttpMethod.Get, null, stop);
            if (past.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("无法确认 Trakt 已看记录，暂缓提交。");
            if (past.GetArrayLength() != 0) return null;
            stop.ThrowIfCancellationRequested();
            if (canSend?.Invoke() == false) throw new InvalidOperationException("同步设置已变更，暂缓提交。");
            var payload = new Dictionary<string, object> { [media.Plural] = new[] { new { ids, watched_at = At() } } };
            var result = await AuthedAsync("sync/history", HttpMethod.Post, payload, stop);
            if (result.Prop("added").Number(media.Plural) is not > 0)
                throw new InvalidDataException("Trakt 没有确认新增此观看记录。");
        }
        else if (job.Action == "rating")
        {
            // A queued vote can outlive the window, the cache revision or a lost POST response.
            var scores = await ReadPersonalScoresAsync(media.Kind, media.Plural, stop);
            if (scores.TryGetValue(media.Key, out int recorded)) return recorded;
            stop.ThrowIfCancellationRequested();
            if (canSend?.Invoke() == false)
                throw new InvalidOperationException("评分或同步设置已变更，请重新核对。");
            var payload = new Dictionary<string, object> { [media.Plural] = new[] { new { ids, rating = (int)job.Value, rated_at = At() } } };
            var result = await AuthedAsync("sync/ratings", HttpMethod.Post, payload, stop);
            if (result.Prop("added").Number(media.Plural) is not > 0 && result.Prop("updated").Number(media.Plural) is not > 0 &&
                result.Prop("existing").Number(media.Plural) is not > 0)
                throw new InvalidDataException("Trakt 没有确认保存此评分。");
            return (int)job.Value;
        }
        else
        {
            var kind = media.Kind == Kind.Movie ? "movie" : "episode";
            var payload = new Dictionary<string, object> { [kind] = new { ids }, ["progress"] = job.Value };
            var result = await AuthedAsync("scrobble/pause", HttpMethod.Post, payload, stop);
            if (result.Text("action") != "pause") throw new InvalidDataException("Trakt 没有确认保存续播进度。");
        }
        return null;
    }
}
