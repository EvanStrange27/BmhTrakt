using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;

namespace BmhTrakt;

internal enum AutoBlackState { Unavailable, Bright, Black }

internal static class AutoBlackScreen
{
    // AutoBlack's CoverWindow uses these flags and excludes itself from capture.
    private const int OverlayStyles = 0x00000008 | 0x00000020 | 0x00000080 | 0x00080000 | 0x08000000;
    private const uint ExcludedFromCapture = 0x11;
    private const int ExtendedStyle = -20;
    private const int CloakedAttribute = 14;

    public static AutoBlackState Read()
    {
        var owners = new HashSet<uint>();
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("AutoBlack"))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == current.SessionId && !process.HasExited)
                        owners.Add((uint)process.Id);
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        if (owners.Count == 0) return AutoBlackState.Unavailable;

        // Use the same physical coordinates as AutoBlack on mixed-DPI desktops.
        var previousDpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previousDpi == IntPtr.Zero) return AutoBlackState.Unavailable;
        try
        {
            var monitors = new List<Rectangle>();
            if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, hdc, bounds, data) =>
                {
                    monitors.Add(Marshal.PtrToStructure<NativeRect>(bounds).ToRectangle());
                    return true;
                }, IntPtr.Zero) || monitors.Count == 0)
                return AutoBlackState.Unavailable;

            var covers = new List<Rectangle>();
            if (!EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out var owner);
                    if (owners.Contains(owner) && ReadCover(window) is Rectangle bounds)
                        covers.Add(bounds);
                    return true;
                }, IntPtr.Zero))
                return AutoBlackState.Unavailable;

            return CoversAllDisplays(monitors, covers) ? AutoBlackState.Black : AutoBlackState.Bright;
        }
        finally { SetThreadDpiAwarenessContext(previousDpi); }
    }

    private static Rectangle? ReadCover(IntPtr window)
    {
        if (!IsWindowVisible(window) || IsIconic(window) ||
            (GetWindowLong(window, ExtendedStyle) & OverlayStyles) != OverlayStyles ||
            DwmGetWindowAttribute(window, CloakedAttribute, out int cloaked, sizeof(int)) != 0 || cloaked != 0 ||
            !GetWindowDisplayAffinity(window, out var affinity) || affinity != ExcludedFromCapture)
            return null;

        return GetWindowRect(window, out var bounds) ? bounds.ToRectangle() : null;
    }

    internal static bool CoversAllDisplays(IReadOnlyCollection<Rectangle> monitors, IReadOnlyCollection<Rectangle> covers) =>
        monitors.Count > 0 && monitors.All(covers.Contains);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr hdc, IntPtr bounds, IntPtr data);
    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(IntPtr window, out uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
}
