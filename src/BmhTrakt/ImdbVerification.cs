using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BmhTrakt;

internal sealed partial class TrayApp
{
    private readonly SemaphoreSlim imdbWake = new(0, 1);
    private Task? imdbWorker;

    private void WakeImdbChecks()
    {
        try { imdbWake.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task RunImdbChecksAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var candidate = runner.Live ? store.ReadDrafts()
                    .Where(d => !d.ImdbDone && d.State != "skipped" && d.Stars.HasValue && d.ImdbCheck is { CanSubmit: false })
                    .OrderBy(d => d.ImdbCheck!.Due).FirstOrDefault() : null;
                var delay = candidate is null ? TimeSpan.FromHours(1) : candidate.ImdbCheck!.Due - DateTimeOffset.UtcNow;
                if (candidate is null || delay > TimeSpan.Zero)
                {
                    await imdbWake.WaitAsync(delay > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : delay, stop);
                    continue;
                }
                await VerifyImdbDraftAsync(candidate, store.CurrentAccount, null, stop);
                if (store.FindDraft(candidate.Media.Key)?.ImdbCheck == candidate.ImdbCheck)
                    await Task.Delay(TimeSpan.FromSeconds(15), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception) { await Task.Delay(TimeSpan.FromMinutes(1), stop); }
        }
    }

    private async Task VerifyImdbDraftAsync(Draft draft, string? account, System.Windows.Window? owner, CancellationToken stop)
    {
        var check = draft.ImdbCheck!;
        if (!runner.Live || account != store.CurrentAccount) return;
        PageReply result;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (owner is null) timeout.CancelAfter(TimeSpan.FromSeconds(55));
            using var browser = new SiteBrowser(RatingSite.Imdb, owner);
            await browser.StartAsync(timeout.Token);
            result = await WebRatings.VerifyImdbAsync(browser, draft, owner is not null, timeout.Token);
        }
        catch (Exception) when (!stop.IsCancellationRequested) { result = new("wait"); }
        if (stop.IsCancellationRequested || !runner.Live) return;
        var next = AfterImdbCheck(check, draft.Stars!.Value, result, DateTimeOffset.UtcNow);
        store.UpdateImdbCheck(draft, check.Target, account, next, confirmed: next is null);
    }

    internal static ImdbCheck? AfterImdbCheck(ImdbCheck check, int expected, PageReply result, DateTimeOffset now)
    {
        int? actual = result.State == "score" && int.TryParse(result.Value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int value) && value is >= 1 and <= 10 ? value : null;
        if (actual == expected) return null;
        string status = result.State switch
        {
            "login" or "challenge" or "viewer" => result.State,
            "score" when actual.HasValue => "different",
            "unrated" => "unrated",
            _ => "waiting"
        };
        // A just-sent vote may take a moment to appear on a fresh page.
        if (!check.Legacy && check.Tries == 0 && status is "unrated" or "different") status = "waiting";
        int seconds = check.Tries switch { 0 => 15, 1 => 60, 2 => 300, _ => 1800 };
        return check with { Tries = Math.Min(10, check.Tries + 1), Status = status, WebsiteStars = actual,
            Due = now.AddSeconds(seconds) };
    }
}
