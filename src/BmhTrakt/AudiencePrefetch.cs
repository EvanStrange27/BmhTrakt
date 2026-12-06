using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

internal enum AudiencePriority { NewDraft, CurrentEpisode, NextEpisode }
internal sealed record AudienceCandidate(Media Media, string? ShowImdb, AudiencePriority Priority);

internal static class AudiencePrefetch
{
    public static IReadOnlyList<AudienceCandidate> Select(IEnumerable<Media> newDrafts, IReadOnlyList<ListedItem>? previous,
        CatalogResult latest, WatchedEpisodes watched, DateTimeOffset now)
    {
        var old = (previous ?? []).ToDictionary(item => item.Media.Key, item => item.Progress);
        var active = latest.Items.Where(item => item.Media.Kind == Kind.Episode && item.Media.ShowId is > 0 && item.Progress > 0)
            .DistinctBy(item => item.Media.ShowId)
            .Where(item => !watched.Contains(item.Media) &&
                Math.Abs(old.GetValueOrDefault(item.Media.Key) - item.Progress) >= 0.0001)
            .Select(item => item.Media).ToArray();

        var next = active.Select(item => NextEpisode(item, latest.Shows))
            .OfType<Media>().Where(item => item.Aired <= now);
        AudienceCandidate Candidate(Media media, AudiencePriority priority) =>
            new(media, latest.Shows.GetValueOrDefault(media.ShowId ?? -1)?.Imdb, priority);

        return newDrafts.Where(media => media.Kind is Kind.Episode or Kind.Season)
            .Select(media => Candidate(media, AudiencePriority.NewDraft))
            .Concat(active.SelectMany(WithSeason).Select(media => Candidate(media, AudiencePriority.CurrentEpisode)))
            .Concat(next.SelectMany(WithSeason).Select(media => Candidate(media, AudiencePriority.NextEpisode)))
            .DistinctBy(item => item.Media.Key).ToArray();
    }

    private static IEnumerable<Media> WithSeason(Media episode)
    {
        yield return episode;
        if (SyncRules.SeasonInvitation(episode) is { } season) yield return season;
    }

    private static Media? NextEpisode(Media current, IReadOnlyDictionary<int, ShowCatalog> shows)
    {
        if (current.ShowId is not int id || !shows.TryGetValue(id, out var show)) return null;
        return show.Episodes.Where(item => item.Season > 0 &&
            (item.Season > current.Season || (item.Season == current.Season && item.Episode > current.Episode)))
            .OrderBy(item => item.Season).ThenBy(item => item.Episode).FirstOrDefault();
    }
}
