using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

internal sealed record PendingMatch(RecentItem Item, bool Notified = false, bool Deleted = false);

internal sealed class PendingMatches(LocalStore store)
{
    private const string StorageKey = "pending_matches";

    private PendingMatch[] All() => store.GetJson<PendingMatch[]>(StorageKey) ?? [];

    public PendingMatch[] Read(bool deleted = false) => All().Where(m => m.Deleted == deleted).ToArray();

    // Keep the decision with the exact card, so a progress change or a restart
    // cannot re-queue it. A successful resolution clears the decision too.
    public bool SetDeleted(string key, bool deleted)
    {
        var entries = All();
        int index = Array.FindIndex(entries, m => m.Item.Key == key && m.Deleted != deleted);
        if (index < 0) return false;
        entries[index] = entries[index] with { Deleted = deleted, Notified = true };
        store.SetJson(StorageKey, entries);
        return true;
    }

    public void Observe(IReadOnlyList<RecentItem> seen, IReadOnlyList<RecentItem> unmatched)
    {
        var prior = All();
        var pending = prior.ToDictionary(entry => entry.Item.Key);
        var unresolved = unmatched.Select(item => item.Key).ToHashSet();
        foreach (var item in seen)
            if (!unresolved.Contains(item.Key)) pending.Remove(item.Key);
        foreach (var item in unmatched)
            pending[item.Key] = pending.TryGetValue(item.Key, out var existing) ? existing with { Item = item } : new(item);
        SaveIfChanged(prior, pending.Values.ToArray());
    }

    public void MarkNotified(IEnumerable<PendingMatch> matches)
    {
        var keys = matches.Select(entry => entry.Item.Key).ToHashSet();
        var prior = All();
        SaveIfChanged(prior, prior.Select(entry => keys.Contains(entry.Item.Key) ? entry with { Notified = true } : entry).ToArray());
    }

    private void SaveIfChanged(PendingMatch[] prior, PendingMatch[] updated)
    {
        if (!prior.SequenceEqual(updated)) store.SetJson(StorageKey, updated);
    }
}

internal enum SyncHealth { Unknown, Healthy, SourceFailure, TransferFailure, AuthorizationRequired }

internal sealed record SyncIncident(SyncHealth Problem = SyncHealth.Unknown, int Consecutive = 0, bool Notified = false)
{
    public (SyncIncident State, bool ShowIssue, bool ShowRecovery) Observe(SyncHealth signal)
    {
        if (signal == SyncHealth.Unknown) return (this, false, false);
        if (signal == SyncHealth.Healthy) return (new(), false, Notified);
        var next = signal == Problem ? this with { Consecutive = Math.Min(2, Consecutive + 1) } : new(signal, 1);
        bool due = !next.Notified && (signal == SyncHealth.AuthorizationRequired || next.Consecutive >= 2);
        return (next, due, false);
    }
}

internal sealed record DeliveryResult(SyncHealth Health, string? Message = null, int Uploaded = 0);
