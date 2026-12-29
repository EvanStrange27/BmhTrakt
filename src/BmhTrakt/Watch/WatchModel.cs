using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace BmhTrakt;

internal sealed record WatchAccounts(string Trakt, string Imdb, string Douban)
{
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    [JsonIgnore] public string Key => Hash(Trakt + "/" + Imdb + "/" + Douban);
}

internal sealed record TraktPlay(Media Media, DateTimeOffset? At, string? ShowImdb = null);
internal sealed record WatchSeason(Media Season, Media[] Episodes, int Count)
{
    // An aired-episode count alone doesn't prove that a season has ended.
    public bool Complete(DateTimeOffset now) => Count > 0 && Episodes.Length == Count &&
        Episodes.Select(ep => ep.Id).Distinct().Count() == Count &&
        Episodes.Select(ep => ep.Episode).Order().SequenceEqual(Enumerable.Range(1, Count).Select(n => (int?)n)) &&
        Episodes.All(ep => ep.Season == Season.Season && ep.ShowId == Season.ShowId && ep.Aired <= now);
}

internal sealed record WatchShow(int Id, string Title, string? Imdb, bool Ended, WatchSeason[] Seasons, DateTimeOffset At);
internal sealed record WatchBinding(Media Media, string? Douban, string? WholeSeries = null,
    bool VerifyEpisodes = false, bool ScopeOnly = false);
internal sealed record WatchLink(string Imdb, int Season = 0);

internal sealed class WatchIndex
{
    private static readonly Lazy<WatchIndex> Bundled = new(Load);
    public static WatchIndex Instance => Bundled.Value;
    public readonly Dictionary<string, WatchLink> ByDouban = new();
    public readonly Dictionary<WatchLink, string> ByImdb = new();

    private static WatchIndex Load()
    {
        using var compressed = typeof(WatchIndex).Assembly.GetManifestResourceStream("BmhTrakt.Watch.Wikidata.gz")!;
        using var reader = new StreamReader(new GZipStream(compressed, CompressionMode.Decompress));
        var index = new WatchIndex();
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split('\t');
            var link = new WatchLink(parts[1], int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture));
            index.ByDouban.Add(parts[0], link);
            index.ByImdb.Add(link, parts[0]);
        }
        return index;
    }
}

// Cached metadata is separate from a complete, internally consistent observation.
// Cancelling a long scan can keep successful lookups without publishing half a list.
internal sealed class WatchCatalog
{
    public Dictionary<string, Media> Titles { get; init; } = new();
    public Dictionary<int, WatchShow> Shows { get; init; } = new();
    public Dictionary<string, ImdbEpisodeList> EpisodeIds { get; init; } = new();
    public Dictionary<string, EpisodeMatch> Repairs { get; init; } = new();
    public Dictionary<string, WatchTitle> Details { get; init; } = new();
    public Dictionary<string, DateTimeOffset> Misses { get; init; } = new();
    public Dictionary<string, WatchBinding> Confirmed { get; init; } = new();
    public HashSet<string> IgnoredDrafts { get; init; } = new();
}

internal sealed record WatchSnapshot(WatchAccounts Accounts, DateTimeOffset At, DateTimeOffset FullAt,
    Dictionary<string, TraktPlay> Trakt, Dictionary<string, int> Ratings, string Revision,
    Dictionary<string, WatchTitle> Imdb, Dictionary<string, WatchTitle> Douban);

internal sealed record WatchOptions(bool Ratings = false, bool Private = true, bool Automatic = false, int Minutes = 60);
internal sealed record WatchLog(DateTimeOffset At, string Title, string Action, bool Failed);

internal sealed class WatchJournal
{
    public WatchOptions Options { get; set; } = new();
    public HashSet<string> Excluded { get; init; } = new();
    public HashSet<string> DeletedMatches { get; init; } = new();
    public HashSet<string> Approved { get; init; } = new();
    // A combined write may have succeeded only for the watch. Restoring it may
    // drop that part, but never add a new target, change the score, or re-watch.
    public Dictionary<string, string> AfterWatch { get; init; } = new();
    public Dictionary<string, string> Errors { get; init; } = new();
    public Dictionary<string, string> Interruptions { get; init; } = new();
    public List<WatchLog> Events { get; init; } = new();
    public HashSet<string> PriorSignals { get; set; } = new();
    public HashSet<string> Removed { get; init; } = new();
    public bool Paused { get; set; }
    public DateTimeOffset? NextRun { get; set; }
    public string? CatalogWarning { get; set; }

    public void Log(string title, string action, bool failed = false)
    {
        Events.Insert(0, new(DateTimeOffset.Now, title, action, failed));
        if (Events.Count > 500) Events.RemoveRange(500, Events.Count - 500);
    }
}

internal sealed record WatchOperation(Media Media, RatingSite Site, string Id, bool AddWatch, DateTimeOffset? At,
    int? Rating, bool Private, string Origin, string? ExpectedImdb = null, int? ExpectedCount = null,
    EpisodeMatch? Link = null, bool SeasonReview = false)
{
    public string Target => Site + "/" + Id;
    public bool ManualReview => SeasonReview || Link is { BySequence: true } or { ReviewEvidence: not null };
    // An approval never survives a change of target, action, score, visibility or mapping.
    public string Key => $"{Media.Key}|{Target}|{AddWatch}|{Rating}|{Private}|{Origin}|{ExpectedImdb}/{ExpectedCount}|" +
        (Link is not null ? $"{Link.Series}/{Link.Title.Season}/{Link.Title.Episode}/{Link.BySequence}|" +
            (Link.Edition is not null ? $"edition-v1/{Link.Replaces}|" :
                Link.Replaces is string old ? $"repair-v1/{old}|" :
                Link.ByPosition ? "position|" : Link.ReviewEvidence is not null ? "range-v1|" : "") :
            SeasonReview ? "review|" : "") +
        (Site == RatingSite.Trakt && AddWatch ? At?.ToUnixTimeSeconds() : null);
    public string? RatingOnlyKey => AddWatch && Rating.HasValue ? (this with { AddWatch = false }).Key : null;
    public string Action => Site.Name() + (AddWatch ? " 标记已看" : "") +
        (Rating.HasValue ? $" 评 {Rating}/{Site.Stars(10)}" : "") +
        (Link is not null ? " · " + Link.Note : SeasonReview ? " · 包含跨季对应的单集，需手动确认" : "");
}

internal sealed record WatchRow(string Key, string Title, Media? Media, string? ImdbId, string? DoubanId,
    bool Trakt, bool Imdb, bool Douban, DateTimeOffset? At, string? Issue, List<WatchOperation> Tasks,
    string[] Signals, bool Excluded, string? Failure, string? Scope = null,
    int? TraktRating = null, int? ImdbRating = null, int? DoubanRating = null, string? ParentKey = null)
{
    public bool MatchDeleted { get; init; }
    public bool NeedsMatch => Issue is not null && !MatchDeleted;
    public bool Pending => Tasks.Count > 0 && !Excluded;
    public bool Review => Pending && Tasks.Any(task => task.ManualReview);
    // Older journals recorded unattempted operations alongside actual write errors.
    internal static bool IsDeferred(string? error) => error?.Contains("已暂停访问", StringComparison.Ordinal) == true;
    public bool Deferred => IsDeferred(Failure);
    public bool Failed => Failure is not null && !Deferred;
    public bool Group => Media?.Kind == Kind.Season && (!Trakt || !Imdb) || Key.StartsWith("I:", StringComparison.Ordinal) && Scope is not null;
    public bool Done => !Group && !Pending && !Excluded && Issue is null && Failure is null;
    public string Reason => Excluded ? "已排除" : Failure ?? Issue ?? (Pending ? "待同步" : "已同步");
    public string Detail => string.Join(" · ", new[] { Scope, Failure, Issue }
        .Concat(Tasks.Select(job => job.Action)).Where(s => !string.IsNullOrEmpty(s)).Distinct());
    public IEnumerable<string> Identities()
    {
        yield return Key;
        if (DoubanId is not null) yield return "D:" + DoubanId;
        if (ImdbId is not null && Media?.Kind != Kind.Season && !Key.StartsWith("D:", StringComparison.Ordinal))
            yield return "I:" + ImdbId;
    }
}

internal sealed record WatchView(WatchSnapshot Snapshot, WatchCatalog Catalog, WatchJournal Journal, WatchRow[] Rows)
{
    public WatchRow[] IncludeEpisodes(WatchRow[] selected)
    {
        var seasons = selected.Where(row => !row.Excluded && row.Media?.Kind == Kind.Season)
            .Select(row => row.Key).ToHashSet();
        if (seasons.Count == 0) return selected;
        return selected.Concat(Rows.Where(row => row.Pending && row.ParentKey is { } key && seasons.Contains(key)))
            .DistinctBy(row => row.Key).ToArray();
    }
}
