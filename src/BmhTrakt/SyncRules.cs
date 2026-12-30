using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BmhTrakt;

internal enum Kind { Movie, Episode, Season }

internal sealed record RecentItem(string Title, int? Year, int? Season, int? Episode, double Progress)
{
    public bool IsEpisode => Episode.HasValue;
    public string Display => Episode is int episode
        ? Season is int season ? $"{Title} · 第 {season} 季第 {episode} 集" : $"{Title} · 第 {episode} 集"
        : Year.HasValue ? $"{Title}（{Year}）" : Title;
    public string TitleKey => (IsEpisode ? "show:" : "movie:") + Normalize(Title) + (Year is int year ? ":" + year : "");
    public string Key => IsEpisode ? $"{TitleKey}:{Season}:{Episode}" : TitleKey;

    public static string Normalize(string value) => new(value.Normalize(NormalizationForm.FormKC)
        .Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}

internal sealed record Media(Kind Kind, int Id, string Title, int? Year = null, int? ShowId = null,
    int? Season = null, int? Episode = null, string? Imdb = null, int? SeasonId = null,
    string? EpisodeType = null, DateTimeOffset? Aired = null)
{
    public string Key => $"{Kind}:{Id}";
    public string Label => Kind switch
    {
        Kind.Episode => $"{Title} · 第 {Season} 季第 {Episode} 集",
        Kind.Season => $"{Title} · 第 {Season} 季",
        _ => Year is int year ? $"{Title}（{year}）" : Title
    };
    public string Plural => Kind switch { Kind.Movie => "movies", Kind.Season => "seasons", _ => "episodes" };
    public bool IsFinale => EpisodeType is "season_finale" or "series_finale";
}

internal sealed record ListedItem(Media Media, double Progress);
internal sealed record ShowCatalog(bool Ongoing, IReadOnlyList<Media> Episodes, string? Imdb = null);
internal sealed record Change(Media Media, double Progress, bool Watched, bool Inferred = false);
internal sealed record SyncJob(Media Media, string Action, double Value, DateTimeOffset At, bool Inferred = false)
{
    public string Key => Action + ":" + Media.Key;
}
internal sealed record Draft(Media Media, int? Stars = null, string Comment = "", string State = "new",
    bool TraktDone = false, bool ImdbDone = false, bool DoubanDone = false, string? DoubanUrl = null,
    ImdbCheck? ImdbCheck = null, int? TraktStars = null, int? ImdbStars = null, int? DoubanStars = null);

internal static partial class RecentCaption
{
    [GeneratedRegex(@"^(.+?)\s+(?:第\s*([\d零一二两三四五六七八九十百]+)\s*季\s*)?第\s*([\d零一二两三四五六七八九十百]+)\s*[集话話](?:\b|\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ChineseEpisode();

    [GeneratedRegex(@"^(.+?)\s+[Ss](\d+)\s*[Ee](\d+)(?:\b|\s|$)", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedEpisode();

    [GeneratedRegex(@"^(.+?)\s*[(（]((?:19|20)\d{2})[)）]$", RegexOptions.CultureInvariant)]
    private static partial Regex TitleYear();

    [GeneratedRegex(@"^(\d{1,3}:\d{2}(?::\d{2})?)\s*[/／]\s*(\d{1,3}:\d{2}(?::\d{2})?)$", RegexOptions.CultureInvariant)]
    private static partial Regex Timeline();

    public static RecentItem? Parse(IEnumerable<string> labels, double percentage, string? caption = null)
    {
        var texts = labels.Select(label => label.Trim()).Where(label => label.Length != 0).Distinct().ToList();
        foreach (var text in texts)
        {
            var time = Timeline().Match(text);
            if (time.Success && Seconds(time.Groups[2].Value) is > 0 and var duration)
                percentage = 100 * Seconds(time.Groups[1].Value) / duration;
        }
        if (!double.IsFinite(percentage) || percentage < 0 || percentage > 101) return null;
        percentage = Math.Min(percentage, 100);
        if (!string.IsNullOrWhiteSpace(caption) && !texts.Contains(caption))
            texts.Insert(0, caption);
        foreach (var text in texts)
        {
            var match = ChineseEpisode().Match(text);
            if (!match.Success) match = NumberedEpisode().Match(text);
            if (!match.Success) continue;
            var episode = Number(match.Groups[3].Value);
            if (episode is not > 0) return null;
            return new(match.Groups[1].Value.Trim(), null, Number(match.Groups[2].Value), episode, percentage);
        }
        var movie = texts.FirstOrDefault(text => !Timeline().IsMatch(text) && RecentItem.Normalize(text).Length >= 1);
        if (movie is null) return null;
        var year = TitleYear().Match(movie);
        return year.Success ? new(year.Groups[1].Value.Trim(), int.Parse(year.Groups[2].Value, CultureInfo.InvariantCulture), null, null, percentage)
            : new(movie, null, null, null, percentage);
    }

    private static double Seconds(string clock) => clock.Split(':').Aggregate(0d,
        (seconds, part) => seconds * 60 + int.Parse(part, CultureInfo.InvariantCulture));

    internal static int? Number(string value)
    {
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)) return number;
        if (value.Length == 0) return null;
        const string digits = "零一二三四五六七八九";
        int total = 0, digit = 0;
        foreach (var ch in value)
        {
            if (ch is '十' or '百')
            {
                total += (digit == 0 ? 1 : digit) * (ch == '十' ? 10 : 100);
                digit = 0;
            }
            else
            {
                digit = ch == '两' ? 2 : digits.IndexOf(ch);
                if (digit < 0) return null;
            }
        }
        return total + digit;
    }
}

internal static class SyncRules
{
    public static int DoubanStars(int stars) => stars is >= 1 and <= 10 ? (stars + 1) / 2
        : throw new ArgumentOutOfRangeException(nameof(stars));

    public static double Threshold(Media media, ShowCatalog? catalog, DateTimeOffset now)
    {
        if (media.Kind != Kind.Episode) return 85;
        if (media.IsFinale) return 70;
        return catalog?.Ongoing == true && Aired(catalog, now).LastOrDefault()?.Id == media.Id ? 70 : 85;
    }

    public static IReadOnlyList<Change> Compare(IReadOnlyList<ListedItem> previous, IReadOnlyList<ListedItem> current,
        IReadOnlyDictionary<int, ShowCatalog> catalogs, DateTimeOffset now, IReadOnlySet<int>? seenShows = null,
        bool includeProgress = true)
    {
        var old = previous.ToDictionary(item => item.Media.Key);
        var changes = new Dictionary<string, Change>();
        foreach (var item in includeProgress ? current : Array.Empty<ListedItem>())
        {
            var media = item.Media;
            var catalog = media.ShowId is int showId ? catalogs.GetValueOrDefault(showId) : null;
            var threshold = Threshold(media, catalog, now);
            if (old.TryGetValue(media.Key, out var former) && Math.Abs(former.Progress - item.Progress) < 0.0001)
                continue;
            if (item.Progress >= 1)
                changes[media.Key] = new(media, item.Progress, item.Progress >= threshold);
        }
        var oldHeads = EpisodeHeads(previous);
        foreach (var (showId, head) in EpisodeHeads(current))
        {
            if (head.Progress <= 0 || !catalogs.TryGetValue(showId, out var catalog)) continue;
            var aired = Aired(catalog, now).Where(e => e.ShowId == showId && e.Episode > 0 && e.Id > 0).ToArray();
            var end = Array.FindIndex(aired, e => e.Id == head.Media.Id && e.Season == head.Media.Season &&
                e.Episode == head.Media.Episode);
            if (end <= 0) continue;
            if (aired.DistinctBy(e => e.Id).Count() != aired.Length ||
                aired.DistinctBy(e => (e.Season, e.Episode)).Count() != aired.Length) continue;
            // On the first played card start at the first aired regular episode. An
            // old show falling out of Recent Watching must not become new again.
            int start = 0;
            if (oldHeads.TryGetValue(showId, out var former) && former.Progress > 0)
                start = Array.FindIndex(aired, media => media.Id == former.Media.Id);
            else if (seenShows?.Contains(showId) == true) continue;
            if (start < 0 || end <= start) continue;
            foreach (var media in aired[start..end])
                if (!changes.TryGetValue(media.Key, out var direct) || !direct.Watched)
                    changes[media.Key] = new(media, 100, true, true);
        }
        return changes.Values.ToArray();
    }

    public static IReadOnlyList<ListedItem> NextBaseline(IReadOnlyList<ListedItem>? previous, IReadOnlyList<ListedItem> current)
    {
        if (previous is null) return current;
        var oldHeads = EpisodeHeads(previous);
        var held = new List<ListedItem>();
        foreach (var (showId, head) in EpisodeHeads(current))
        {
            if (head.Progress > 0 || !oldHeads.TryGetValue(showId, out var former) || former.Progress <= 0) continue;
            // A new card can appear at 0% before playback starts. Keep the last played episode first for this show.
            held.Add(current.FirstOrDefault(item => item.Media.Key == former.Media.Key && item.Progress > 0) ?? former);
        }
        return held.Count == 0 ? current : held.Concat(current).DistinctBy(item => item.Media.Key).ToArray();
    }

    internal static Dictionary<int, ListedItem> EpisodeHeads(IReadOnlyList<ListedItem> items) => items
        .Where(item => item.Media is { Kind: Kind.Episode, ShowId: > 0, Season: > 0, Episode: > 0 })
        .GroupBy(item => item.Media.ShowId!.Value).ToDictionary(group => group.Key, group => group.First());

    private static Media[] Aired(ShowCatalog catalog, DateTimeOffset now) => catalog.Episodes
        .Where(episode => episode.Season > 0 && episode.Aired is { } date && date <= now)
        .OrderBy(episode => episode.Season).ThenBy(episode => episode.Episode).ToArray();

    public static Media? SeasonInvitation(Media media) => media.IsFinale && media.SeasonId is int id && media.Kind == Kind.Episode
        ? new(Kind.Season, id, media.Title, media.Year, media.ShowId, media.Season) : null;
}
