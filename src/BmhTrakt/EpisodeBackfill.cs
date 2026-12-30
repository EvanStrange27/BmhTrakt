using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record EpisodeBackfill(string Title, string Plan, Media[] Missing, int? Confirmed = null,
    int? Notified = null, string? Message = null);

internal sealed partial class SyncRunner
{
    // Existing baselines have no reliable "first seen" time. Only revisit a
    // particular series on explicit request, without running a general sync.
    internal IEnumerable<ListedItem> BackfillHeads() =>
        SyncRules.EpisodeHeads(store.GetJson<ListedItem[]>("baseline") ?? []).Values.Where(i => i.Progress > 0);

    internal Task<EpisodeBackfill?> BackfillAsync(string key, string? approved, CancellationToken stop) =>
        AccountOperationAsync<EpisodeBackfill?>(async () =>
        {
            var head = BackfillHeads().SingleOrDefault(i => i.Media.Key == key);
            if (head?.Media.ShowId is not int id || approved is not null && !Live) return null;
            var account = await trakt.CheckAccountAsync(stop);
            var show = await trakt.WatchShowAsync(id.ToString(CultureInfo.InvariantCulture), stop);
            var catalog = new ShowCatalog(!show.Ended, show.Seasons.SelectMany(s => s.Episodes).ToArray(), show.Imdb);
            if (show.Id != id || catalog.Episodes.Count(e => e.Id == head.Media.Id &&
                e.Season == head.Media.Season && e.Episode == head.Media.Episode) != 1) return null;
            var activity = await trakt.LastActivitiesAsync(stop);
            var watched = await trakt.WatchedEpisodesAsync(store.GetJson<WatchedEpisodes>("cloud_watched_episodes"), stop, activity);
            var at = DateTimeOffset.UtcNow;
            var changes = SyncRules.Compare([], [head], new Dictionary<int, ShowCatalog> { [id] = catalog }, at,
                includeProgress: false).Where(c => !watched.Contains(c.Media)).ToArray();
            var missing = changes.Select(c => c.Media).ToArray();
            var digest = WatchAccounts.Hash(JsonSerializer.Serialize(new { account, id, key, missing }));
            var result = new EpisodeBackfill(show.Title, digest, missing);
            if (approved is null) return result;
            if (missing.Length == 0 || !string.Equals(approved, digest, StringComparison.OrdinalIgnoreCase)) return null;

            var scores = await RefreshPersonalRatingsAsync(activity, stop);
            stop.ThrowIfCancellationRequested();
            if (!Live || store.CurrentAccount != account) return null;
            store.SaveRound(null, changes, at, scores: scores);
            var keys = missing.Select(e => e.Key).ToHashSet();
            var delivery = await SendPendingAsync(stop, onlyWatches: keys);
            var note = await RefreshRatingHistoryAsync(null, scores, stop, keys);
            var invitations = store.ReadPendingRatings(DateTimeOffset.UtcNow)
                .Where(d => keys.Contains(d.Media.Key) && d.State == "new").ToArray();
            if (Live) DraftsChanged?.Invoke();
            var history = store.GetJson<RatingHistory>("rating_history")?.WatchedAt;
            return result with
            {
                Confirmed = keys.Count(k => history?.ContainsKey(k) == true),
                Notified = invitations.Count(d => store.FindDraft(d.Media.Key)?.State == "pending"),
                Message = delivery.Message + note
            };
        }, stop);
}
