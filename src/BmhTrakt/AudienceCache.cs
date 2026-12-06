using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record AudienceTarget(RatingSite Site, string Url, bool IsImdbSeason = false)
{
    public static AudienceTarget? Episode(string? imdb) =>
        RatingSites.ImdbTitle(imdb) is string url ? new(RatingSite.Imdb, url) : null;

    public static AudienceTarget? ImdbSeason(string? imdb, int? season) =>
        season is >= 0 && RatingSites.ImdbTitle(imdb) is string url
            ? new(RatingSite.Imdb, url + "episodes/?season=" + season.Value.ToString(CultureInfo.InvariantCulture), true)
            : null;
}

internal sealed record CachedAudienceScore(AudienceScore Score, DateTimeOffset FetchedAt)
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    public bool IsFresh(DateTimeOffset now) =>
        now - FetchedAt < TimeSpan.FromHours(Score.Value is null ? 6 : 24);
}

// Requests and the WebView2 reader run on the tray dispatcher. SQLite stores only public scores.
internal sealed class AudienceCache(LocalStore store, TimeProvider clock,
    Func<AudienceTarget, CancellationToken, Task<AudienceScore?>> read, CancellationToken shutdown)
{
    private const int QueueLimit = 8;
    private readonly Dictionary<AudienceTarget, Task<AudienceScore?>> active = new();
    private readonly Dictionary<AudienceTarget, DateTimeOffset> retryAfter = new();
    private Queue<AudienceTarget> pending = new();
    private bool draining;
    private DateTimeOffset pruneAt;

    public CachedAudienceScore? GetCached(AudienceTarget target)
    {
        var entry = store.GetAudienceScore(target);
        return entry is not null && clock.GetUtcNow() - entry.FetchedAt < CachedAudienceScore.Retention ? entry : null;
    }

    public AudienceTarget? ImdbTarget(Media media)
    {
        if (media.Kind == Kind.Episode)
            return AudienceTarget.Episode(store.Get("imdb:" + media.Key)) ?? AudienceTarget.Episode(media.Imdb) ??
                AudienceTarget.Episode(store.GetAudienceImdbId(media.Key));
        if (media.Kind == Kind.Season && media.ShowId is > 0)
            return AudienceTarget.ImdbSeason(store.GetAudienceImdbId(ShowKey(media.ShowId.Value)), media.Season);
        return null;
    }

    public AudienceTarget? DoubanTarget(Media media) =>
        media.Kind == Kind.Season && RatingSite.Douban.Subject(store.FindDraft(media.Key)?.DoubanUrl) is string url
            ? new(RatingSite.Douban, url) : null;

    public void RememberImdb(Media media, string? id)
    {
        if (RatingSites.ImdbTitle(id) is null) return;
        if (media.Kind == Kind.Episode) store.SaveAudienceImdbId(media.Key, id!, clock.GetUtcNow());
        if (media.Kind == Kind.Season && media.ShowId is > 0)
            store.SaveAudienceImdbId(ShowKey(media.ShowId.Value), id!, clock.GetUtcNow());
    }

    private static string ShowKey(int showId) => "show:" + showId.ToString(CultureInfo.InvariantCulture);

    public void Enqueue(IEnumerable<AudienceCandidate> candidates)
    {
        if (shutdown.IsCancellationRequested) return;
        var now = clock.GetUtcNow();
        if (pruneAt <= now)
        {
            store.PruneAudienceScores(now - CachedAudienceScore.Retention);
            pruneAt = now.AddDays(1);
        }
        foreach (var key in retryAfter.Where(item => item.Value <= now).Select(item => item.Key).ToArray())
            retryAfter.Remove(key);

        IEnumerable<AudienceTarget> Targets()
        {
            foreach (var item in candidates)
            {
                var media = item.Media;
                RememberImdb(media, media.Kind == Kind.Episode ? media.Imdb : item.ShowImdb);
                if (ImdbTarget(media) is { } imdb) yield return imdb;
                if (DoubanTarget(media) is { } douban) yield return douban;
            }
        }

        pending = new(Targets().Concat(pending).Distinct().Where(ShouldPrefetch).Take(QueueLimit));
    }

    private bool ShouldPrefetch(AudienceTarget target)
    {
        var now = clock.GetUtcNow();
        return !active.ContainsKey(target) && retryAfter.GetValueOrDefault(target) <= now &&
            GetCached(target)?.IsFresh(now) != true;
    }

    public async Task DrainAsync()
    {
        if (draining) return;
        draining = true;
        try
        {
            while (!shutdown.IsCancellationRequested && pending.TryDequeue(out var target))
            {
                if (ShouldPrefetch(target)) await FetchAsync(target);
            }
        }
        finally { draining = false; }
    }

    public async Task<AudienceScore?> GetAsync(AudienceTarget target, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var cached = GetCached(target);
        if (cached?.IsFresh(clock.GetUtcNow()) == true) return cached.Score;
        if (shutdown.IsCancellationRequested) return cached?.Score;
        return await FetchAsync(target).WaitAsync(stop) ?? cached?.Score;
    }

    private Task<AudienceScore?> FetchAsync(AudienceTarget target)
    {
        if (active.TryGetValue(target, out var existing)) return existing;
        var completion = new TaskCompletionSource<AudienceScore?>(TaskCreationOptions.RunContinuationsAsynchronously);
        active.Add(target, completion.Task);
        _ = FetchCoreAsync(target, completion);
        return completion.Task;
    }

    private async Task FetchCoreAsync(AudienceTarget target, TaskCompletionSource<AudienceScore?> completion)
    {
        AudienceScore? result = null;
        try
        {
            var score = await read(target, shutdown);
            if (!shutdown.IsCancellationRequested && score is not null)
            {
                store.SaveAudienceScore(target, score, clock.GetUtcNow());
                retryAfter.Remove(target);
                result = score;
            }
        }
        catch (Exception error)
        {
            if (!shutdown.IsCancellationRequested)
                Trace.TraceWarning("{0} 观众评分读取失败：{1}", target.Site.Name(), error.Message);
        }
        finally
        {
            if (result is null && !shutdown.IsCancellationRequested) retryAfter[target] = clock.GetUtcNow().AddMinutes(15);
            active.Remove(target);
            completion.SetResult(result);
        }
    }
}
