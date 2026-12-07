using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record CloudPause(Media Media, int? Tmdb, double Progress);
internal sealed record WatchedEpisodes(string Revision, HashSet<int> Ids, Media[]? Items = null)
{
    public bool Contains(Media media) => media.Kind == Kind.Episode && Ids.Contains(media.Id);
}
internal sealed record ResumeWrite(double Target, double? Saved = null);
internal enum ResumeAction { Equal, Import, Export, MissingId }

internal static class ResumeRules
{
    // Trakt rounds percentages. The player stores whole seconds; remember its verified reading.
    public static ResumeAction Decide(CloudPause cloud, double? local, ResumeWrite? write)
    {
        if (write is { Saved: double saved } && Math.Abs(write.Target - cloud.Progress) < 0.005 &&
            (local is null || Math.Abs(saved - local.Value) < 0.005)) return ResumeAction.Equal;
        if (local is double progress)
        {
            if (Math.Abs(progress - cloud.Progress) < 0.005) return ResumeAction.Equal;
            if (progress > cloud.Progress) return ResumeAction.Export;
        }
        return cloud.Tmdb.HasValue ? ResumeAction.Import : ResumeAction.MissingId;
    }

    // A program-opened episode may move to the front before the seek is even saved.
    // Align that show's comparison head without hiding genuine changes in other shows.
    public static IReadOnlyList<Change> Compare(IReadOnlyList<ListedItem> prior, IReadOnlyList<ListedItem> current,
        Dictionary<int, ShowCatalog> shows, DateTimeOffset at, Dictionary<string, ResumeWrite> writes)
    {
        var owned = current.Where(item => OwnsProgress(item, writes)).ToArray();
        var heads = current.Where(i => i.Media.ShowId.HasValue && i.Media.Season > 0)
            .DistinctBy(i => i.Media.ShowId).Where(owned.Contains);
        var comparison = heads.Concat(prior).DistinctBy(item => item.Media.Key).ToArray();
        return SyncRules.Compare(comparison, current, shows, at)
            .Where(change => !owned.Any(i => i.Media.Key == change.Media.Key)).ToArray();
    }

    public static bool OwnsProgress(ListedItem item, Dictionary<string, ResumeWrite> writes) =>
        writes.TryGetValue(item.Media.Key, out var write) &&
        (write.Saved is not double saved || Math.Abs(saved - item.Progress) < 0.005);
}

internal sealed partial class TraktClient
{
    public Task<JsonElement> LastActivitiesAsync(CancellationToken stop) =>
        AuthedAsync("sync/last_activities", HttpMethod.Get, null, stop);

    internal static string ActivityRevision(JsonElement activity, string kind, string field)
    {
        var stamp = activity.Prop(kind).Prop(field);
        return stamp.ValueKind switch
        {
            JsonValueKind.String => stamp.GetString()!,
            JsonValueKind.Null => "",
            _ => throw new InvalidDataException($"Trakt 未提供 {kind}/{field} 的更新时间。")
        };
    }

    public async Task<WatchedEpisodes> WatchedEpisodesAsync(WatchedEpisodes? cached, CancellationToken stop,
        JsonElement? activities = null, bool includeMedia = false)
    {
        var revision = ActivityRevision(activities ?? await LastActivitiesAsync(stop), "episodes", "watched_at");
        if (cached?.Revision == revision && (!includeMedia || cached.Items is not null)) return cached;
        var ids = new HashSet<int>();
        var items = new List<Media>();
        var path = includeMedia ? "sync/history/episodes?extended=full" : "sync/history/episodes";
        await ReadSyncPagesAsync(path, row =>
        {
            if (row.Prop("episode").Prop("ids").Number("trakt") is not int id || id <= 0)
                throw new InvalidDataException("Trakt 单集观看记录缺少标识。");
            ids.Add(id);
            if (includeMedia && HistoryMedia(row, Kind.Episode) is { } media) items.Add(media);
        }, stop);
        return new(revision, ids, includeMedia ? items.DistinctBy(media => media.Id).ToArray() : null);
    }

    public async Task<Dictionary<string, CloudPause>> PlaybackAsync(CancellationToken stop)
    {
        var pauses = new Dictionary<string, CloudPause>();
        foreach (var type in new[] { "movies", "episodes" })
        {
            for (int page = 1; ; page++)
            {
                int? last = null;
                var rows = await AuthedAsync($"sync/playback/{type}?page={page}&limit=100", HttpMethod.Get, null, stop,
                    response =>
                    {
                        if (response.Headers.TryGetValues("X-Pagination-Page-Count", out var values) &&
                            int.TryParse(values.FirstOrDefault(), out int count)) last = count;
                    });
                if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Trakt 暂停记录格式异常。");
                foreach (var row in rows.EnumerateArray())
                {
                    var pause = ParsePause(row);
                    if (pause is not null && (!pauses.TryGetValue(pause.Media.Key, out var other) ||
                        other.Progress < pause.Progress)) pauses[pause.Media.Key] = pause;
                }
                if (last.HasValue ? page >= last : rows.GetArrayLength() < 100) break;
                if (page >= 10000) throw new InvalidDataException("Trakt 暂停记录分页异常。");
            }
        }
        return pauses;
    }

    internal static CloudPause? ParsePause(JsonElement row)
    {
        var episode = row.Text("type") == "episode";
        if (!episode && row.Text("type") != "movie") return null;
        var item = row.Prop(episode ? "episode" : "movie");
        var title = episode ? row.Prop("show") : item;
        if (item.Prop("ids").Number("trakt") is not int id || title.Text("title") is not string name ||
            row.Prop("progress") is not { ValueKind: JsonValueKind.Number } number ||
            !number.TryGetDouble(out var value) || !(value > 0 && value < 100)) return null;
        var media = new Media(episode ? Kind.Episode : Kind.Movie, id, name, title.Number("year"),
            episode ? title.Prop("ids").Number("trakt") : null, item.Number("season"), item.Number("number"));
        int? tmdb = title.Prop("ids").Number("tmdb");
        if (tmdb is <= 0 || episode && (media.Season is null or < 0 || media.Episode is null or <= 0)) tmdb = null;
        return new(media, tmdb, value);
    }

    public async Task<string[]> LibraryTitlesAsync(Media media, CancellationToken stop)
    {
        var path = media.Kind == Kind.Movie ? $"movies/{media.Id}" : $"shows/{media.ShowId}";
        var translations = await RequestAsync(path + "/translations/zh", HttpMethod.Get, null, null, stop);
        return translations.Items().Select(t => t.Text("title")).OfType<string>().Distinct().ToArray();
    }
}
