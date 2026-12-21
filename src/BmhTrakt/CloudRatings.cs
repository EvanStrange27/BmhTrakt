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

internal sealed record RecentWatch(Media Media, DateTimeOffset WatchedAt);
internal sealed record PersonalRatings(string Revision, Dictionary<string, int> Scores);
internal sealed record RatingHistory(string MovieRevision, string EpisodeRevision, Dictionary<string, DateTimeOffset>? WatchedAt)
{
    public static bool IsRecent(DateTimeOffset watchedAt, DateTimeOffset now) =>
        watchedAt >= now.AddDays(-7) && watchedAt <= now;

    public bool Matches(string movies, string episodes) =>
        WatchedAt is not null && MovieRevision == movies && EpisodeRevision == episodes;
}

internal sealed partial class TraktClient
{
    public async Task<IReadOnlyList<RecentWatch>> RecentRatingHistoryAsync(DateTimeOffset now, CancellationToken stop)
    {
        var start = now.UtcDateTime.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var items = new Dictionary<string, RecentWatch>();
        foreach (var (kind, path) in new[]
        {
            (Kind.Movie, $"sync/history/movies?start_at={start}"),
            (Kind.Episode, $"sync/history/episodes?extended=full&start_at={start}")
        })
        {
            await ReadSyncPagesAsync(path, row =>
            {
                if (!DateTimeOffset.TryParse(row.Text("watched_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var watchedAt) ||
                    !RatingHistory.IsRecent(watchedAt, now) || HistoryMedia(row, kind) is not { } media) return;
                if (!items.TryGetValue(media.Key, out var existing) || existing.WatchedAt < watchedAt)
                    items[media.Key] = new(media, watchedAt);
            }, stop);
        }
        return items.Values.ToArray();
    }

    public async Task<PersonalRatings> PersonalRatingsAsync(JsonElement activities, Kind kind, string type,
        PersonalRatings? cached, CancellationToken stop)
    {
        var revision = ActivityRevision(activities, type, "rated_at");
        if (cached?.Revision == revision) return cached;
        return new(revision, await ReadPersonalScoresAsync(kind, type, stop));
    }

    private async Task<Dictionary<string, int>> ReadPersonalScoresAsync(Kind kind, string type, CancellationToken stop)
    {
        var scores = new Dictionary<string, int>();
        await ReadSyncPagesAsync($"sync/ratings/{type}", row =>
        {
            if (row.Prop(type[..^1]).Prop("ids").Number("trakt") is not int id || id <= 0 ||
                row.Number("rating") is not int score || score is < 1 or > 10)
                throw new InvalidDataException($"Trakt 的 {type} 个人评分格式异常。");
            scores.TryAdd($"{kind}:{id}", score);
        }, stop);
        return scores;
    }

    public async Task<Media?> WatchedSeasonAsync(Media episode, CancellationToken stop)
    {
        if (episode is not { ShowId: int showId, Season: int season } || season <= 0) return null;
        try
        {
            if (episode.EpisodeType is null ||
                shows.TryGetValue(showId, out var cached) && cached.Until > DateTimeOffset.UtcNow)
            {
                var title = new Media(Kind.Episode, showId, episode.Title, episode.Year);
                var catalog = await ShowAsync(title, stop);
                if (catalog.Episodes.FirstOrDefault(item => item.Id == episode.Id) is { } found)
                    episode = found;
                if (SyncRules.SeasonInvitation(episode) is { } existing) return existing;
            }
            if (!episode.IsFinale) return null;
            var key = $"trakt_season:{showId}:{season}";
            var seasonId = store.GetJson<int?>(key);
            if (seasonId is null)
            {
                var result = await RequestAsync($"shows/{showId}/seasons/{season}/info", HttpMethod.Get, null, null, stop);
                if (result.Number("number") != season || result.Prop("ids").Number("trakt") is not int id || id <= 0)
                    throw new InvalidDataException("Trakt 整季标识与季终集不匹配。");
                store.SetJson(key, id);
                seasonId = id;
            }
            return SyncRules.SeasonInvitation(episode with { SeasonId = seasonId });
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private static Media? HistoryMedia(JsonElement row, Kind kind)
    {
        var movie = kind == Kind.Movie;
        var item = row.Prop(movie ? "movie" : "episode");
        var title = movie ? item : row.Prop("show");
        var ids = item.Prop("ids");
        var showId = movie ? null : title.Prop("ids").Number("trakt");
        if (ids.Number("trakt") is not int id || id <= 0 || title.Text("title") is not { Length: > 0 } name ||
            !movie && (showId is not > 0 || item.Number("season") is not >= 0 || item.Number("number") is not > 0))
            return null;
        return new(kind, id, name, title.Number("year"), showId, item.Number("season"), item.Number("number"),
            ids.Text("imdb"), EpisodeType: item.Text("episode_type"));
    }

    private async Task ReadSyncPagesAsync(string path, Action<JsonElement> read, CancellationToken stop,
        Action<int>? progress = null, DateTimeOffset? through = null)
    {
        const int requestedLimit = 250;
        // Unbounded history pages may have been cached at different times.
        // Freeze the range once for the entire walk, including all pages.
        if (path.StartsWith("sync/history/", StringComparison.Ordinal))
        {
            var end = (through ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
            path += (path.Contains('?') ? '&' : '?') + "end_at=" + Escape(end);
        }
        var separator = path.Contains('?') ? '&' : '?';
        int? last = null, expected = null;
        int received = 0;
        for (int page = 1; ; page++)
        {
            int limit = requestedLimit;
            var rows = await AuthedAsync($"{path}{separator}page={page}&limit={requestedLimit}", HttpMethod.Get,
                null, stop, response =>
                {
                    if (response.Headers.TryGetValues("X-Pagination-Page", out var indices) &&
                        (!int.TryParse(indices.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int reported) ||
                         reported != page))
                        throw new InvalidDataException("Trakt 返回的页码与请求不符。");
                    if (through.HasValue && response.Headers.TryGetValues("X-Pagination-Item-Count", out var totals))
                    {
                        if (!int.TryParse(totals.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int total) ||
                            expected.HasValue && expected != total)
                            throw new InvalidDataException("Trakt 记录总数已变化，请重新扫描。");
                        expected = total;
                    }
                    if (response.Headers.TryGetValues("X-Pagination-Page-Count", out var pages))
                    {
                        if (!int.TryParse(pages.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                            last.HasValue && last != count)
                            throw new InvalidDataException("Trakt 分页信息异常，请重新核对。");
                        last = count;
                    }
                    if (response.Headers.TryGetValues("X-Pagination-Limit", out var limits) &&
                        int.TryParse(limits.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size > 0)
                        limit = size;
                });
            if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Trakt 返回的列表格式异常：{path}");
            if (last is > 1 && rows.GetArrayLength() == 0)
                throw new InvalidDataException("Trakt 未返回完整列表，请重新核对。");
            foreach (var row in rows.EnumerateArray()) read(row);
            received += rows.GetArrayLength();
            progress?.Invoke(received);
            if (page > 10000 || expected.HasValue && received > expected)
                throw new InvalidDataException("Trakt 返回的分页数量超出预期。");
            if (rows.GetArrayLength() == 0 || (last is > 0 ? page >= last : last is null && rows.GetArrayLength() < limit))
            {
                if (expected.HasValue && received != expected)
                    throw new InvalidDataException("Trakt 未返回完整的记录。");
                return;
            }
        }
    }
}
