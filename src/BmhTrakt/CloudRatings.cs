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

internal sealed record WatchedMovies(string Revision, Media[] Items);
internal sealed record PersonalRatings(string Revision, Dictionary<string, int> Scores);
internal sealed record RatingHistory(string MovieRevision, string EpisodeRevision, HashSet<string> Keys)
{
    public bool Matches(WatchedMovies movies, WatchedEpisodes episodes) =>
        MovieRevision == movies.Revision && EpisodeRevision == episodes.Revision;
}

internal sealed partial class TraktClient
{
    public async Task<WatchedMovies> WatchedMoviesAsync(JsonElement activities, WatchedMovies? cached,
        CancellationToken stop)
    {
        var revision = ActivityRevision(activities, "movies", "watched_at");
        if (cached?.Revision == revision) return cached;
        var items = new Dictionary<int, Media>();
        await ReadSyncPagesAsync("sync/history/movies", row =>
        {
            if (HistoryMedia(row, Kind.Movie) is not { } movie)
                throw new InvalidDataException("Trakt 电影观看记录缺少影片信息。");
            items.TryAdd(movie.Id, movie);
        }, stop);
        return new(revision, items.Values.ToArray());
    }

    public async Task<PersonalRatings> PersonalRatingsAsync(JsonElement activities, Kind kind, string type,
        PersonalRatings? cached, CancellationToken stop)
    {
        var revision = ActivityRevision(activities, type, "rated_at");
        if (cached?.Revision == revision) return cached;
        var scores = new Dictionary<string, int>();
        await ReadSyncPagesAsync($"sync/ratings/{type}", row =>
        {
            if (row.Prop(type[..^1]).Prop("ids").Number("trakt") is not int id || id <= 0 ||
                row.Number("rating") is not int score || score is < 1 or > 10)
                throw new InvalidDataException($"Trakt 的 {type} 个人评分格式异常。");
            scores.TryAdd($"{kind}:{id}", score);
        }, stop);
        return new(revision, scores);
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

    private async Task ReadSyncPagesAsync(string path, Action<JsonElement> read, CancellationToken stop)
    {
        const int requestedLimit = 250;
        var separator = path.Contains('?') ? '&' : '?';
        for (int page = 1; ; page++)
        {
            int? last = null;
            int limit = requestedLimit;
            var rows = await AuthedAsync($"{path}{separator}page={page}&limit={requestedLimit}", HttpMethod.Get,
                null, stop, response =>
                {
                    if (response.Headers.TryGetValues("X-Pagination-Page-Count", out var pages) &&
                        int.TryParse(pages.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
                        last = count;
                    if (response.Headers.TryGetValues("X-Pagination-Limit", out var limits) &&
                        int.TryParse(limits.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out int size) && size > 0)
                        limit = size;
                });
            if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"Trakt 返回的列表格式异常：{path}");
            foreach (var row in rows.EnumerateArray()) read(row);
            if (rows.GetArrayLength() == 0 || (last is > 0 ? page >= last : last is null && rows.GetArrayLength() < limit))
                return;
        }
    }
}
