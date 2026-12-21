using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal interface IWatchSession : IDisposable
{
    void Bind(WatchAccounts profile);
    Task<WatchAccounts> IdentifyAsync(WatchAccounts? previous, RatingSite? changed);
    Task<WatchSnapshot> ScanAsync(WatchSnapshot? prior, bool ratings);
    Task<WatchLookup?> LookupAsync(string imdb);
    Task<Media> MovieAsync(string slug);
    Task<WatchShow> ShowAsync(string slug);
    Task<WatchTitle?> DetailAsync(RatingSite site, string id);
    Task<WatchTitle?> SearchAsync(string imdb);
    Task<ExternalEpisode[]> EpisodesAsync(string imdb);
    Task<WatchReceipt> WriteAsync(WatchOperation task);
}

// Coordinate with the existing playback and rating workers. Do not hold the
// playback lock across an entire import or while waiting on the other services.
internal sealed class WatchSession(LocalStore store, SyncRunner runner, TraktClient trakt,
    Func<RatingSite, SemaphoreSlim> gate, Action<string> progress, CancellationToken stop) : IWatchSession
{
    private readonly WatchService imdb = new(RatingSite.Imdb);
    private readonly WatchService douban = new(RatingSite.Douban);
    private WatchAccounts? accounts;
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
        accounts = new(slug, i.Result.Owner, d.Result.Owner);
        Guard(false);
        return new(accounts, now, prior?.FullAt ?? now, t.Result.History, t.Result.Ratings, t.Result.Revision,
            i.Result.Items, d.Result.Items);
    }

    public void Bind(WatchAccounts profile) => accounts = profile;

    private void Guard(bool writing)
    {
        stop.ThrowIfCancellationRequested();
        if (accounts is null || accounts.Trakt != store.CurrentAccount || !trakt.IsAuthorized)
            throw new WatchFailure("Trakt 账号已变更，请重新扫描。");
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
        Guard(false);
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
        Guard(false);
        return imdb.EpisodesAsync(id, accounts!.Imdb, stop);
    }, stop);

    public Task<WatchReceipt> WriteAsync(WatchOperation task)
    {
        if (task.Site == RatingSite.Trakt)
            return TraktAsync(() => trakt.WriteWatchAsync(task,
                () => runner.Live && store.CurrentAccount == accounts!.Trakt && trakt.IsAuthorized, stop), true);
        return Locked(task.Site, () =>
        {
            Guard(true);
            return task.Site == RatingSite.Imdb ? imdb.WriteAsync(task, accounts!.Imdb, stop) :
                douban.WriteAsync(task, accounts!.Douban, stop);
        }, stop);
    }

    public void Dispose() { imdb.Dispose(); douban.Dispose(); }
}
