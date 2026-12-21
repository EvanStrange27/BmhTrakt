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

internal sealed record WatchLookup(Media? Title, int? ShowId = null);
internal sealed record TraktLibrary(Dictionary<string, TraktPlay> History, Dictionary<string, int> Ratings, string Revision);

internal sealed partial class TraktClient
{
    public async Task<TraktLibrary> WatchLibraryAsync(WatchSnapshot? previous, bool ratings,
        Action<string> progress, CancellationToken stop)
    {
        var activity = await LastActivitiesAsync(stop);
        string revision = ActivityRevision(activity, "movies", "watched_at") + "/" +
            ActivityRevision(activity, "episodes", "watched_at");
        var history = new Dictionary<string, TraktPlay>();
        if (previous?.Revision == revision) history = new(previous.Trakt);
        else
        {
            var through = DateTimeOffset.UtcNow;
            foreach (var kind in new[] { Kind.Movie, Kind.Episode })
            {
                var path = kind == Kind.Movie ? "sync/history/movies" : "sync/history/episodes";
                var seen = new HashSet<long>();
                await ReadSyncPagesAsync(path, row =>
                {
                    var entry = row.Prop("id");
                    if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt64(out long id) && !seen.Add(id))
                        throw new WatchFailure("Trakt 分页包含重复记录，请重新扫描。");
                    var media = HistoryMedia(row, kind) ?? throw new InvalidDataException("Trakt 观看记录缺少条目标识。");
                    DateTimeOffset? at = DateTimeOffset.TryParse(row.Text("watched_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var t) && t > DateTimeOffset.UnixEpoch ? t : null;
                    if (!history.TryGetValue(media.Key, out var old) || at.HasValue && (old.At is null || old.At < at))
                        history[media.Key] = new(media, at, row.Prop("show").Prop("ids").Text("imdb"));
                }, stop, count => progress($"Trakt · {(kind == Kind.Movie ? "电影" : "单集")}已读 {count} 条"), through);
            }
        }
        var scores = new Dictionary<string, int>();
        if (ratings)
        {
            foreach (var (kind, type) in new[] { (Kind.Movie, "movies"), (Kind.Episode, "episodes"), (Kind.Season, "seasons") })
            {
                progress("Trakt · 核对个人评分");
                foreach (var pair in await ReadPersonalScoresAsync(kind, type, stop)) scores.Add(pair.Key, pair.Value);
            }
        }
        return new(history, scores, revision);
    }

    public async Task<WatchLookup?> WatchLookupAsync(string imdb, CancellationToken stop)
    {
        if (RatingSites.ImdbTitle(imdb) is null) return null;
        var json = await RequestAsync($"search/imdb/{imdb}", HttpMethod.Get, null, null, stop);
        if (json.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Trakt 查询未返回列表。");
        var matches = json.Items().Where(row => row.Text("type") is string type &&
            row.Prop(type).Prop("ids").Text("imdb") == imdb).ToArray();
        if (matches.Length != 1) return null;
        var match = matches[0];
        return match.Text("type") switch
        {
            "movie" when HistoryMedia(match, Kind.Movie) is { } movie => new(movie),
            "episode" when HistoryMedia(match, Kind.Episode) is { } episode => new(episode, episode.ShowId),
            "show" when match.Prop("show").Prop("ids").Number("trakt") is > 0 and var show => new(null, show),
            _ => null
        };
    }

    public async Task<Media> WatchMovieAsync(string slug, CancellationToken stop)
    {
        var item = await RequestAsync($"movies/{Escape(slug)}", HttpMethod.Get, null, null, stop);
        var ids = item.Prop("ids");
        if (ids.Number("trakt") is not int id || id <= 0 || item.Text("title") is not string name)
            throw new InvalidDataException("Trakt 电影编号无效。");
        return new(Kind.Movie, id, name, item.Number("year"), Imdb: ids.Text("imdb"));
    }

    public async Task<WatchShow> WatchShowAsync(string slug, CancellationToken stop)
    {
        var info = await RequestAsync($"shows/{Escape(slug)}?extended=full", HttpMethod.Get, null, null, stop);
        var ids = info.Prop("ids");
        if (ids.Number("trakt") is not int id || id <= 0 || info.Text("title") is not string name ||
            RatingSites.ImdbTitle(slug) is not null && ids.Text("imdb") != slug)
            throw new InvalidDataException("Trakt 剧集编号无效。");
        await Task.Delay(650, stop);
        var seasons = await RequestAsync($"shows/{id}/seasons?extended=full,episodes", HttpMethod.Get, null, null, stop);
        if (seasons.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Trakt 季目录不可用。");
        var result = new List<WatchSeason>();
        foreach (var s in seasons.Items())
        {
            if (s.Number("number") is not int number || number <= 0 ||
                s.Prop("ids").Number("trakt") is not int seasonId || seasonId <= 0) continue;
            var season = new Media(Kind.Season, seasonId, name, info.Number("year"), id, number);
            var episodes = new List<Media>();
            var listed = s.Prop("episodes");
            if (listed.ValueKind != JsonValueKind.Array ||
                listed.Items().Any(e => e.Prop("first_aired").ValueKind == JsonValueKind.Undefined))
            {
                await Task.Delay(650, stop);
                listed = await RequestAsync($"shows/{id}/seasons/{number}?extended=full", HttpMethod.Get, null, null, stop);
            }
            foreach (var e in listed.Items())
            {
                var keys = e.Prop("ids");
                if (e.Number("season") != number || e.Number("number") is not int episode || episode <= 0 ||
                    keys.Number("trakt") is not int epId || epId <= 0) continue;
                DateTimeOffset? aired = DateTimeOffset.TryParse(e.Text("first_aired"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                episodes.Add(new(Kind.Episode, epId, name, season.Year, id, number, episode,
                    keys.Text("imdb"), seasonId, e.Text("episode_type"), aired));
            }
            result.Add(new(season, episodes.ToArray(), s.Number("episode_count") ?? 0));
        }
        bool ended = info.Text("status") is "ended" or "canceled" or "cancelled";
        if (ended && result.OrderBy(s => s.Season.Season).LastOrDefault() is { } last &&
            last.Complete(DateTimeOffset.UtcNow))
        {
            var end = Array.FindIndex(last.Episodes, e => e.Episode == last.Count);
            if (end >= 0) last.Episodes[end] = last.Episodes[end] with { EpisodeType = "series_finale" };
        }
        return new(id, name, ids.Text("imdb"), ended, result.ToArray(), DateTimeOffset.UtcNow);
    }

    // Run under the same gate as playback and login. Preflight and read back
    // a single title, even after an ambiguous network failure or a restart.
    public async Task<WatchReceipt> WriteWatchAsync(WatchOperation action, Func<bool> current, CancellationToken stop,
        bool fromQueue = false)
    {
        var media = action.Media;
        void Guard()
        {
            stop.ThrowIfCancellationRequested();
            if (!current()) throw new WatchFailure("同步模式或账号已变更。");
        }
        Guard();
        if (action.AddWatch && media.Kind == Kind.Season) throw new WatchFailure("整季必须按单集写入。");
        if (action.AddWatch || fromQueue && media.Kind != Kind.Season)
        {
            var path = $"sync/history/{media.Plural}/{media.Id}?limit=1";
            async Task<bool> Watched()
            {
                var rows = await AuthedAsync(path, HttpMethod.Get, null, stop);
                if (rows.ValueKind != JsonValueKind.Array) throw new WatchFailure("Trakt 未能核对已有记录。", code: "schema");
                if (rows.GetArrayLength() == 0) return false;
                if (rows[0].Prop(media.Plural[..^1]).Prop("ids").Number("trakt") != media.Id)
                    throw new WatchFailure("Trakt 观看历史与目标不符。", false, "mapping");
                return true;
            }
            if (!await Watched())
            {
                if (!action.AddWatch)
                    throw new WatchFailure("Trakt 已无这条观看记录，跳过评分。", false, "verify");
                Guard();
                var when = action.At ?? DateTimeOffset.UnixEpoch;
                if (when > DateTimeOffset.UtcNow) when = DateTimeOffset.UtcNow;
                var row = new { ids = new { trakt = media.Id }, watched_at = when.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) };
                var payload = new Dictionary<string, object> { [media.Plural] = new[] { row } };
                var result = await AuthedAsync("sync/history", HttpMethod.Post, payload, stop);
                if (result.Prop("added").Number(media.Plural) is not > 0)
                    throw new WatchFailure("Trakt 观看记录待回读。", false, "verify");
                if (store.CurrentAccount is { } account) store.RememberImportedWatch(account, media, when);
                if (!await Watched()) throw new WatchFailure("Trakt 观看记录待回读。", false, "verify");
                if (action.Rating.HasValue) await Task.Delay(1100, stop);
            }
        }
        int? score = null;
        if (action.Rating is int rating)
        {
            Guard();
            var job = new SyncJob(media, "rating", rating, DateTimeOffset.UtcNow);
            await DeliverAsync(job, stop, current);
            if (!(await ReadPersonalScoresAsync(media.Kind, media.Plural, stop)).TryGetValue(media.Key, out int confirmed))
                throw new WatchFailure("Trakt 评分待回读。", false, "verify");
            score = confirmed;
        }
        return new(action.Id, true, score);
    }
}
