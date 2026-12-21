using System;
using System.Linq;
using System.Text.Json;

namespace BmhTrakt;

internal sealed record WatchPlan(string Digest, WatchOperation[] Tasks)
{
    public static WatchPlan Build(WatchView view, RatingSite site, string scope, string? key)
    {
        var tasks = view.Rows.Where(r => r.Pending && (key is null || r.Key == key))
            .SelectMany(r => r.Tasks).Where(t => t.Site == site && (scope switch
            {
                "queued" => view.Journal.Approved.Contains(t.Key),
                "pending" => !t.ManualReview && !view.Journal.Approved.Contains(t.Key),
                "review" => t.ManualReview && !view.Journal.Approved.Contains(t.Key),
                _ => false
            })).DistinctBy(t => t.Key).ToArray();
        if (tasks.Select(t => t.Target).Distinct().Count() != tasks.Length)
            throw new WatchFailure("同一目标有多个操作，请先核对匹配。");
        var digest = Hash(view, new { site, scope, key, keys = tasks.Select(t => t.Key).Order(StringComparer.Ordinal) });
        return new(digest, tasks);
    }

    public static string Hash(WatchView view, object selection) =>
        WatchAccounts.Hash(JsonSerializer.Serialize(new
        {
            view.Snapshot.Accounts.Key, view.Snapshot.At, view.Journal.Options.Ratings, view.Journal.Options.Private, selection
        }));
}
