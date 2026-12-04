using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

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
                    .Where(d => !d.ImdbDone && d.State != "skipped" && d.Stars.HasValue && d.ImdbCheck is { CanSubmit: false, HasMcpSession: true })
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

    private async Task VerifyImdbDraftAsync(Draft draft, string? account, Window? owner, CancellationToken stop)
    {
        var check = draft.ImdbCheck!;
        if (!runner.Live || account != store.CurrentAccount) return;
        ImdbRead result;
        string? verifiedViewer = null;
        await imdbMcpGate.WaitAsync(stop);
        try
        {
            if (!runner.Live || account != store.CurrentAccount || store.FindDraft(draft.Media.Key)?.ImdbCheck != check) return;
            var viewer = McpProcess.ImdbViewer();
            if (viewer is null) result = new("login");
            else if (check.Viewer != viewer && owner is null) result = new("viewer");
            else
            {
                if (check.Viewer != viewer && MessageBox.Show(owner!,
                        "请确认当前登录的是提交这条评分时使用的 IMDb 账号。",
                        "核对 IMDb 评分", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                await using var process = await McpProcess.OpenAsync(RatingSite.Imdb, stop);
                var rating = await new McpRatings(RatingSite.Imdb, process.Client).ReadImdbAsync(check.Target, draft.Media.Kind, stop);
                if (McpProcess.ImdbViewer() != viewer) result = new("viewer");
                else
                {
                    verifiedViewer = viewer;
                    result = rating.Stars.HasValue ? new("score", rating.Stars) : new("unrated");
                }
            }
        }
        catch (RatingToolException error) when (!stop.IsCancellationRequested) { result = new(error.State); }
        catch (Exception) when (!stop.IsCancellationRequested) { result = new("wait"); }
        finally { imdbMcpGate.Release(); }
        if (stop.IsCancellationRequested || !runner.Live) return;
        var next = AfterImdbCheck(check, draft.Stars!.Value, result, DateTimeOffset.UtcNow);
        if (next is not null && verifiedViewer is not null) next = next with { Viewer = verifiedViewer };
        store.UpdateImdbCheck(draft, check.Target, account, next, confirmed: next is null);
    }

    internal static ImdbCheck? AfterImdbCheck(ImdbCheck check, int expected, ImdbRead result, DateTimeOffset now)
    {
        int? actual = result.State == "score" && result.Stars is >= 1 and <= 10 ? result.Stars : null;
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
