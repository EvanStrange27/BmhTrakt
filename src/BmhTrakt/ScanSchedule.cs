using System;
using System.Globalization;

namespace BmhTrakt;

internal enum ScanTrigger { Scheduled, Manual, PlaybackExit }
internal enum ClientActivity { Unknown, Closed, Library, Playing }

internal sealed class ScanSchedule
{
    public const string IntervalKey = "scan_interval_minutes";
    public const int DefaultMinutes = 60;
    private const long SaveDelay = 2_000;
    private long scheduledAt;
    private long? playbackAt;
    private bool wasPlaying;
    private int playbackRevision;
    public bool HasPlaybackRequest => playbackAt.HasValue;

    public static bool TryMinutes(string? text, out int minutes) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out minutes) && minutes > 0;

    public void ResetInterval(int minutes, long now) => scheduledAt = now + minutes * 60_000L;

    public TimeSpan UntilScheduled(long now) =>
        TimeSpan.FromMilliseconds(Math.Clamp(scheduledAt - now, 1, (long)TimeSpan.FromHours(12).TotalMilliseconds));

    public bool TakeScheduled(int minutes, long now)
    {
        if (now < scheduledAt) return false;
        ResetInterval(minutes, now);
        return true;
    }

    public void Observe(ClientActivity activity, long now)
    {
        if (activity == ClientActivity.Playing) wasPlaying = true;
        if (!wasPlaying || activity is not (ClientActivity.Closed or ClientActivity.Library)) return;
        wasPlaying = false;
        playbackAt = now + SaveDelay;
        playbackRevision++;
    }

    public int? ReadyPlayback(ClientActivity activity, long now) =>
        activity is ClientActivity.Closed or ClientActivity.Library && playbackAt is long due && now >= due
            ? playbackRevision : null;

    public void FinishPlayback(int revision, long now, bool read, bool actionableFailure)
    {
        if (revision != playbackRevision) return;
        playbackAt = read ? null : now + (actionableFailure ? 30_000 : SaveDelay);
    }
}
