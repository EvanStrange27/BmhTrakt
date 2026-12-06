using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace BmhTrakt;

internal sealed class PlaybackMonitor : IDisposable
{
    private const uint ObjectCreate = 0x8000, ObjectShow = 0x8002, ObjectHide = 0x8003;
    private const uint ObjectNameChange = 0x800C;
    private const uint SkipOwnProcess = 2; // The hook runs out of context.
    private readonly DispatcherTimer timer;
    private readonly Action<ClientActivity> observed;
    private readonly Func<bool> pending;
    private readonly Func<int> playbackRevision;
    private readonly WinEvent callback;
    private readonly IntPtr windowsHook, nameHook;
    private bool sampleRequested = true;
    private bool sampling, disposed;
    private long sampledAt;
    private IntPtr knownPlayer;

    public PlaybackMonitor(Dispatcher dispatcher, Action<ClientActivity> observed, Func<bool> pending, Func<int> playbackRevision)
    {
        this.observed = observed;
        this.playbackRevision = playbackRevision;
        this.pending = pending;
        callback = OnWindowChanged;
        windowsHook = SetWinEventHook(ObjectCreate, ObjectHide, IntPtr.Zero, callback, 0, 0, SkipOwnProcess);
        nameHook = SetWinEventHook(ObjectNameChange, ObjectNameChange, IntPtr.Zero, callback, 0, 0, SkipOwnProcess);
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += Sample;
        timer.Start();
    }

    private void OnWindowChanged(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (objectId != 0 || childId != 0 || window == IntPtr.Zero) return;
        if (window == knownPlayer || (type is ObjectCreate or ObjectShow or ObjectHide or ObjectNameChange
            && RecentReader.IsClientSurface(window)))
            sampleRequested = true;
    }

    private async void Sample(object? sender, EventArgs args)
    {
        if (disposed || sampling) return;
        var now = Environment.TickCount64;
        if (!sampleRequested && now - sampledAt < (pending() || knownPlayer != IntPtr.Zero ? 1_000 : 5_000)) return;
        sampling = true;
        sampleRequested = false;
        sampledAt = now;
        var prior = knownPlayer;
        var revision = playbackRevision();
        try
        {
            var snapshot = await Task.Run(() => RecentReader.InspectClient(prior));
            if (disposed || revision != playbackRevision()) return;
            knownPlayer = snapshot.Player;
            observed(snapshot.Activity);
        }
        finally { sampling = false; }
    }

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        if (windowsHook != IntPtr.Zero) UnhookWinEvent(windowsHook);
        if (nameHook != IntPtr.Zero) UnhookWinEvent(nameHook);
    }

    private delegate void WinEvent(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
        WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
}
