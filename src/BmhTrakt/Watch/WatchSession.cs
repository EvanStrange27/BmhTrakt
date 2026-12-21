using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal interface IWatchSession : IDisposable
{
    void Bind(WatchAccounts profile);
    Task VerifyTargetAsync(RatingSite site);
    Task<WatchAccounts> IdentifyAsync(WatchAccounts? previous, RatingSite? changed);
    Task<WatchSnapshot> ScanAsync(WatchSnapshot? prior, bool ratings);
    Task<WatchLookup?> LookupAsync(string imdb);
    Task<Media> MovieAsync(string slug);
    Task<WatchShow> ShowAsync(string slug);
    Task<WatchTitle?> DetailAsync(RatingSite site, string id);
    Task<WatchTitle?> SearchAsync(string imdb);
    Task<ExternalEpisode[]> EpisodesAsync(string imdb);
    Task<WatchReceipt> WriteAsync(WatchOperation task);
    Task<WatchReceipt[]> WriteWatchesAsync(WatchOperation[] tasks) =>
        throw new WatchFailure("当前助手不支持分组，请逐条核对。", code: "batch");
}

// Coordinate with the existing playback and rating workers. Do not hold the
// playback lock across an entire import or while waiting on the other services.
internal sealed class WatchSession(LocalStore store, SyncRunner runner, TraktClient trakt,
    Func<RatingSite, SemaphoreSlim> gate, Action<string> progress, CancellationToken stop) : IWatchSession
{
    private readonly WatchService imdb = new(RatingSite.Imdb);
    private readonly WatchService douban = new(RatingSite.Douban);
    private WatchAccounts? accounts;
    private HashSet<RatingSite>? verifiedTargets;
    private long nextTrakt;

    // A single in-app login only replaces that service's credentials. After
    // a restart or an older release losing its active pointer, verify all three.
    public async Task<WatchAccounts> IdentifyAsync(WatchAccounts? previous, RatingSite? changed)
    {
        stop.ThrowIfCancellationRequested();
        if (!trakt.IsAuthorized) throw new WatchFailure("请先在「检查连接与登录」中授权 Trakt。");
        bool Verify(RatingSite site) => previous is null || changed is null || changed == site;
        var slug = Verify(RatingSite.Trakt)
            ? await runner.AccountOperationAsync(() => trakt.CheckAccountAsync(stop), stop) : previous!.Trakt;
        var i = Verify(RatingSite.Imdb)
            ? await Locked(RatingSite.Imdb, () => imdb.OwnerAsync(stop), stop) : previous!.Imdb;
        var d = Verify(RatingSite.Douban)
            ? await Locked(RatingSite.Douban, () => douban.OwnerAsync(stop), stop) : previous!.Douban;
        verifiedTargets = null;
        accounts = new(slug, i, d);
        Guard(false);
        return accounts;
    }

    public async Task<WatchSnapshot> ScanAsync(WatchSnapshot? prior, bool ratings)
    {
        stop.ThrowIfCancellationRequested();
        progress("正在核对三个平台的账号…");
        if (!trakt.IsAuthorized) throw new WatchFailure("请先在「检查连接与登录」中授权 Trakt。");
        var slug = await runner.AccountOperationAsync(() => trakt.CheckAccountAsync(stop), stop);
        if (prior is not null && prior.Accounts.Trakt != slug) prior = null;
        var now = DateTimeOffset.UtcNow;
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(stop);
        async Task<T> Reading<T>(Func<Task<T>> action)
        {
            try { return await action(); }
            catch { reads.Cancel(); throw; }
        }
        var t = Reading(() => runner.AccountOperationAsync(
            () => trakt.WatchLibraryAsync(prior, ratings, progress, reads.Token), reads.Token));
        Task<WatchList> List(WatchService service, RatingSite site, WatchList? old) =>
            Reading(() => Locked(site, () => service.ReadHistoryAsync(old, progress, reads.Token), reads.Token));
        var i = List(imdb, RatingSite.Imdb, prior is null ? null : new(prior.Accounts.Imdb, prior.Imdb));
        var d = List(douban, RatingSite.Douban, prior is null ? null : new(prior.Accounts.Douban, prior.Douban));
        await Task.WhenAll(t, i, d);
        verifiedTargets = null;
        accounts = new(slug, i.Result.Owner, d.Result.Owner);
        Guard(false);
        return new(accounts, now, prior?.FullAt ?? now, t.Result.History, t.Result.Ratings, t.Result.Revision,
            i.Result.Items, d.Result.Items);
    }

    public void Bind(WatchAccounts profile)
    {
        accounts = profile;
        verifiedTargets = [];
    }

    // A saved queue already identifies its sources. Never rediscover or
    // replace them while checking a destination, even on resume.
    public async Task VerifyTargetAsync(RatingSite site)
    {
        if (accounts is null || verifiedTargets is null)
            throw new WatchFailure("请先载入待同步队列。", code: "account");
        var profile = accounts;
        verifiedTargets.Remove(site);
        await TargetAsync(site, async () =>
        {
            Guard(true, site);
            bool matches;
            switch (site)
            {
                case RatingSite.Trakt:
                    try { matches = await TraktAsync(() => trakt.CheckAccountAsync(stop), true) == profile.Trakt; }
                    catch (InvalidOperationException) { matches = false; }
                    break;
                case RatingSite.Imdb:
                    matches = await Locked(site, () => imdb.OwnerAsync(stop), stop) == profile.Imdb;
                    break;
                case RatingSite.Douban:
                    matches = await Locked(site, () => douban.OwnerAsync(stop), stop) == profile.Douban;
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(site));
            }
            Guard(true, site);
            if (!matches || accounts != profile)
                throw new WatchFailure(site.Name() + " 账号与队列不符，请登录原账号再继续。", code: "account");
            return true;
        });
        verifiedTargets.Add(site);
    }

    private void Guard(bool writing, RatingSite site = RatingSite.Trakt)
    {
        stop.ThrowIfCancellationRequested();
        if (accounts is null || accounts.Trakt != store.CurrentAccount)
            throw new WatchFailure("本地账号已切换，请恢复原账号再继续。", code: "account");
        if (site == RatingSite.Trakt && !trakt.IsAuthorized)
            throw new WatchFailure("请先在「检查连接与登录」中授权 Trakt。", code: "login");
        if (writing && !runner.Live) throw new WatchFailure("已切换到预览模式，停止写入。");
    }

    private async Task<T> Locked<T>(RatingSite site, Func<Task<T>> action, CancellationToken token)
    {
        var mutex = gate(site);
        await mutex.WaitAsync(token);
        try { token.ThrowIfCancellationRequested(); return await action(); }
        finally { mutex.Release(); }
    }

    private async Task<T> TraktAsync<T>(Func<Task<T>> operation, bool writing = false)
    {
        var wait = nextTrakt - Environment.TickCount64;
        if (wait > 0) await Task.Delay((int)wait, stop);
        try
        {
            return await runner.AccountOperationAsync(() => { Guard(writing); return operation(); }, stop);
        }
        finally { nextTrakt = Environment.TickCount64 + (writing ? 1150 : 650); }
    }

    public Task<WatchLookup?> LookupAsync(string imdbId) => TraktAsync(() => trakt.WatchLookupAsync(imdbId, stop));
    public Task<Media> MovieAsync(string slug) => TraktAsync(() => trakt.WatchMovieAsync(slug, stop));
    public Task<WatchShow> ShowAsync(string slug) => TraktAsync(() => trakt.WatchShowAsync(slug, stop));

    public Task<WatchTitle?> DetailAsync(RatingSite site, string id) => Locked(site, () =>
    {
        Guard(false, site);
        return site == RatingSite.Douban ? douban.DetailAsync(id, accounts!.Douban, stop) :
            imdb.DetailAsync(id, accounts!.Imdb, stop);
    }, stop);

    public Task<WatchTitle?> SearchAsync(string id) => Locked(RatingSite.Douban, () =>
    {
        Guard(false);
        return douban.SearchDoubanAsync(id, accounts!.Douban, stop);
    }, stop);

    public Task<ExternalEpisode[]> EpisodesAsync(string id) => Locked(RatingSite.Imdb, () =>
    {
        Guard(false, RatingSite.Imdb);
        return imdb.EpisodesAsync(id, accounts!.Imdb, stop);
    }, stop);

    public Task<WatchReceipt> WriteAsync(WatchOperation task)
    {
        if (verifiedTargets is null) return WriteOnceAsync(task);
        if (!verifiedTargets.Contains(task.Site))
            throw new WatchFailure(task.Site.Name() + " 目标账号尚未核验。", code: "account");
        return TargetAsync(task.Site, () => WriteOnceAsync(task));
    }

    public Task<WatchReceipt[]> WriteWatchesAsync(WatchOperation[] tasks)
    {
        const RatingSite site = RatingSite.Imdb;
        if (verifiedTargets?.Contains(site) != true)
            throw new WatchFailure("IMDb 目标账号尚未核验。", code: "account");
        if (tasks.Length is < 1 or > 10 ||
            tasks.Any(t => t.Site != site || !t.AddWatch || t.Rating.HasValue) ||
            tasks.Select(t => t.Id).Distinct().Count() != tasks.Length)
            throw new WatchFailure("仅可分组标记不同的 IMDb 已看条目。", code: "batch");
        return TargetAsync(site, () => Locked(site, () =>
        {
            Guard(true, site);
            return imdb.WriteWatchesAsync(tasks, accounts!.Imdb, stop);
        }, stop));
    }

    // Retry a complete read-before-write transaction, never the POST itself.
    // Release the service lock while waiting. Login, limits and uncertain
    // verification responses must not cause an automatic resubmission.
    private async Task<T> TargetAsync<T>(RatingSite site, Func<Task<T>> operation)
    {
        for (int attempt = 0; ; attempt++)
        {
            stop.ThrowIfCancellationRequested();
            try { return await operation(); }
            catch (Exception ex) when (!stop.IsCancellationRequested &&
                ex is WatchFailure or HttpRequestException or OperationCanceledException)
            {
                var failure = ex switch
                {
                    WatchFailure watch => watch,
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } =>
                        new WatchFailure(site.Name() + " 请重新授权。", code: "login"),
                    HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
                        new WatchFailure(site.Name() + " 访问受限，请稍后再试。", code: "limit"),
                    HttpRequestException { StatusCode: not (null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError) } =>
                        new WatchFailure(site.Name() + " 拒绝了请求，已暂停写入。"),
                    _ => new WatchFailure(site.Name() + " 连接中断或超时。", code: "network")
                };
                if (failure.Code != "network" || attempt >= 2) throw failure;
                int seconds = attempt == 0 ? 2 : 8;
                progress($"{site.Name()} 连接中断，{seconds} 秒后重新核对目标（{attempt + 1}/2）");
                await Task.Delay(TimeSpan.FromSeconds(seconds), stop);
            }
        }
    }

    private Task<WatchReceipt> WriteOnceAsync(WatchOperation task)
    {
        if (task.Site == RatingSite.Trakt)
            return TraktAsync(() => trakt.WriteWatchAsync(task,
                () => runner.Live && store.CurrentAccount == accounts!.Trakt && trakt.IsAuthorized, stop,
                fromQueue: verifiedTargets is not null), true);
        return Locked(task.Site, () =>
        {
            Guard(true, task.Site);
            return task.Site == RatingSite.Imdb ? imdb.WriteAsync(task, accounts!.Imdb, stop) :
                douban.WriteAsync(task, accounts!.Douban, stop);
        }, stop);
    }

    public void Dispose() { imdb.Dispose(); douban.Dispose(); }
}
