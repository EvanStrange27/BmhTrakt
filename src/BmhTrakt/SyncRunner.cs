using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed record Preview(ReadResult Read, IReadOnlyList<Change> Changes, string Message,
    SyncHealth TraktHealth = SyncHealth.Unknown);
internal sealed record ObservedRound(DateTimeOffset At, IReadOnlyList<RecentItem> Items);

internal sealed class SyncRunner(LocalStore store, RecentReader reader, TraktClient trakt)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    internal bool IsBusy => gate.CurrentCount == 0;
    public Preview? Last { get; private set; }
    public PendingMatches Mappings { get; } = new(store);
    public bool Live { get => store.Get("live") == "1"; set => store.Set("live", value ? "1" : null); }
    public event Action? DraftsChanged;

    public async Task WaitUntilIdleAsync()
    {
        await gate.WaitAsync();
        gate.Release();
    }

    public async Task<Preview?> RunAsync(ScanTrigger trigger, CancellationToken stop)
    {
        if (!await gate.WaitAsync(0, stop)) return null;
        var read = new ReadResult(false, "本轮失败", Array.Empty<RecentItem>());
        var live = Live;
        try
        {
            read = await Task.Run(() => reader.Read(trigger, stop), stop);
            var changes = new List<Change>();
            var note = read.Message;
            var now = DateTimeOffset.UtcNow;
            var rounds = live ? store.GetJson<List<ObservedRound>>("unprocessed") ?? new() : new List<ObservedRound>();
            if (read.Success && (rounds.Count == 0 || !rounds[^1].Items.SequenceEqual(read.Items)))
            {
                rounds.Add(new(now, read.Items));
                if (live) store.SetJson("unprocessed", rounds);
            }
            if (rounds.Count > 0 && trakt.ClientId is not null)
            {
                var key = live ? "baseline" : "preview_baseline";
                IReadOnlyList<ListedItem>? prior = store.GetJson<List<ListedItem>>(key);
                for (int i = 0; i < rounds.Count; i++)
                {
                    if (live && !Live) break;
                    var round = rounds[i];
                    var catalog = await trakt.ResolveAsync(round.Items, stop);
                    if (live && !Live) break;
                    Mappings.Observe(round.Items, catalog.Unmatched);
                    var hasSnapshot = catalog.Items.Count > 0 || round.Items.Count == 0;
                    var delta = hasSnapshot && prior is not null
                        ? SyncRules.Compare(prior, catalog.Items, catalog.Shows, round.At) : Array.Empty<Change>();
                    changes.AddRange(delta);
                    var snapshot = hasSnapshot ? SyncRules.NextBaseline(prior, catalog.Items) : null;
                    if (live) store.SaveRound(snapshot, delta, round.At, rounds.Skip(i + 1).ToArray());
                    else if (snapshot is not null) store.SetJson(key, snapshot);
                    if (snapshot is not null)
                    {
                        if (prior is null) note += " 已建立基线。";
                        prior = snapshot;
                    }
                }
            }
            else if (read.Success) note += " 填写 Trakt Client ID 后可预览判定。";
            var pending = Mappings.Read().Length;
            if (pending > 0) note += $" {pending} 条待匹配 Trakt。";
            Last = new(read, changes, note);
            if (live && Live)
            {
                DraftsChanged?.Invoke();
                var delivery = await SendPendingAsync(stop);
                var health = delivery.Health == SyncHealth.Unknown && rounds.Count > 0
                    ? SyncHealth.Healthy : delivery.Health;
                Last = Last with
                {
                    Message = delivery.Message is null ? Last.Message : Last.Message + " " + delivery.Message,
                    TraktHealth = health
                };
            }
            return Last;
        }
        catch (Exception e) when (!stop.IsCancellationRequested)
        {
            return Last = new(read, Array.Empty<Change>(), $"{read.Message} {e.Message}",
                live && Live ? ProblemFor(e) : SyncHealth.Unknown);
        }
        finally { gate.Release(); }
    }

    public async Task<DeliveryResult> SendPendingAsync(CancellationToken stop, bool acquire = false)
    {
        if (acquire) await gate.WaitAsync(stop);
        try
        {
            if (!Live) return new(SyncHealth.Unknown, "预览模式，记录留在本地。");
            if (!trakt.IsAuthorized) return new(SyncHealth.AuthorizationRequired, "等待 Trakt 授权。");
            var result = new DeliveryResult(SyncHealth.Unknown);
            foreach (var job in store.Queue())
            {
                if (!Live) break;
                try
                {
                    await trakt.DeliverAsync(job, stop);
                    store.Sent(job);
                    if (result.Health == SyncHealth.Unknown) result = new(SyncHealth.Healthy);
                }
                catch (HttpRequestException e)
                {
                    result = new(ProblemFor(e), $"Trakt 暂未保存 · {e.Message}");
                    if (e.StatusCode is null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or
                        HttpStatusCode.TooManyRequests || (int)e.StatusCode >= 500) break;
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    result = new(SyncHealth.TransferFailure, e.Message);
                }
            }
            return result;
        }
        finally { if (acquire) gate.Release(); }
    }

    private static SyncHealth ProblemFor(Exception error) =>
        error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
            ? SyncHealth.AuthorizationRequired : SyncHealth.TransferFailure;

    public Task<bool> SaveMappingAsync(RecentItem item, string id, int? season, CancellationToken stop) => AccountOperationAsync(async () =>
    {
        var mapKey = "mapping:" + item.TitleKey;
        var seasonKey = "season:" + item.Key;
        var previous = store.Get(mapKey);
        var previousSeason = store.Get(seasonKey);
        var mapped = false;
        try
        {
            store.Set(mapKey, id);
            if (item.Season is null && season is not null) store.SetJson(seasonKey, season);
            var result = await trakt.ResolveAsync([item], stop);
            mapped = result.Items.Count > 0;
            if (mapped) Mappings.Observe([item], []);
            return mapped;
        }
        finally
        {
            if (!mapped)
            {
                store.Set(mapKey, previous);
                store.Set(seasonKey, previousSeason);
            }
        }
    }, stop);

    public async Task<T> AccountOperationAsync<T>(Func<Task<T>> operation, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try { return await operation(); }
        finally { gate.Release(); }
    }
}
