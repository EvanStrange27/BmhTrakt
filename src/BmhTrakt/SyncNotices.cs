using System;
using System.Collections.Generic;
using System.Linq;

namespace BmhTrakt;

internal sealed record PendingMatch(RecentItem Item, bool Notified = false);

internal sealed class PendingMatches(LocalStore store)
{
    private const string StorageKey = "pending_matches";

    public PendingMatch[] Read() => store.GetJson<PendingMatch[]>(StorageKey) ?? [];

    public void Observe(IReadOnlyList<RecentItem> seen, IReadOnlyList<RecentItem> unmatched)
    {
        var prior = Read();
        var pending = prior.ToDictionary(entry => entry.Item.Key);
        var unresolved = unmatched.Select(item => item.Key).ToHashSet();
        foreach (var item in seen)
            if (!unresolved.Contains(item.Key)) pending.Remove(item.Key);
        foreach (var item in unmatched)
        {
            bool notified = pending.TryGetValue(item.Key, out var existing) && existing.Notified;
            pending[item.Key] = new(item, notified);
        }
        SaveIfChanged(prior, pending.Values.ToArray());
    }

    public void MarkNotified(IEnumerable<PendingMatch> matches)
    {
        var keys = matches.Select(entry => entry.Item.Key).ToHashSet();
        var prior = Read();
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
