using System;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    // Used by both the virtualized inbox and the editor. This path never opens a
    // match dialog, queues a job or writes to a rating provider.
    private async Task<string?> CheckPersonalAsync(Draft draft, RatingSite site, CancellationToken stop)
    {
        var account = store.CurrentAccount;
        if (!runner.Live || draft.Published(site)) return "待核对";
        if (site == RatingSite.Trakt)
        {
            await runner.CheckPersonalRatingsAsync(draft.Media.Kind, stop);
            return null;
        }

        if (site == RatingSite.Imdb && draft.ImdbCheck is { CanSubmit: false } check) return check.Label;
        if (store.WebRatingTarget(draft, site) is not string target) return "待匹配";
        var gate = McpGate(site);
        await gate.WaitAsync(stop);
        try
        {
            if (!runner.Live || account != store.CurrentAccount || store.FindDraft(draft.Media.Key) is not { } current ||
                current.State == "skipped" || current.Published(site) || store.WebRatingTarget(current, site) != target ||
                site == RatingSite.Imdb && current.ImdbCheck != draft.ImdbCheck) return "待核对";

            var viewer = site == RatingSite.Imdb ? McpProcess.ImdbViewer() : null;
            if (site == RatingSite.Imdb && viewer is null) return "请先在设置中登录 IMDb。";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            await using var process = await McpProcess.OpenAsync(site, timeout.Token);
            var ratings = new McpRatings(site, process.Client);
            var stars = await ratings.ReadPersonalAsync(target, current.Media.Kind, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!runner.Live || account != store.CurrentAccount ||
                site == RatingSite.Imdb && viewer != McpProcess.ImdbViewer()) return "待核对";
            if (stars is int recorded) store.ConfirmWebRating(current, site, target, account, recorded);
            return null;
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        { throw new TimeoutException($"{site.Name()} 个人评分查询超时。"); }
        finally { gate.Release(); }
    }
}
