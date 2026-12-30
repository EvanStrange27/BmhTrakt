using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace BmhTrakt;

internal readonly record struct ClientSnapshot(ClientActivity Activity, IntPtr Library = default, IntPtr Player = default,
    int? WindowlessPid = null);

internal sealed partial class RecentReader
{
    private static readonly int Session = Process.GetCurrentProcess().SessionId;
    private static readonly PropertyCondition LibraryMarker = Id("MenuItemsScrollViewer");
    private static readonly PropertyCondition SeekMarker = Id("SeekBarSlider");
    private static readonly PropertyCondition PlayMarker = Id("PlayPauseButton");

    private static PropertyCondition Id(string id) => new(AutomationElement.AutomationIdProperty, id);

    internal static ClientSnapshot InspectClient(IntPtr knownPlayer = default, int? processOnly = null)
    {
        if (!DesktopAvailable()) return new(ClientActivity.Unknown, Player: knownPlayer);
        var processes = new HashSet<uint>();
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId == Session && !process.HasExited && (processOnly is null || process.Id == processOnly))
                        processes.Add((uint)process.Id);
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        if (processes.Count == 0) return new(ClientActivity.Closed);

        var windows = new List<IntPtr>();
        bool hasWindow = false;
        bool enumerated = EnumWindows((candidate, _) =>
        {
            GetWindowThreadProcessId(candidate, out uint owner);
            if (!processes.Contains(owner)) return true;
            // Hidden windows, dialogs and other window classes also rule out a windowless process.
            hasWindow = true;
            if (IsClientWindowClass(candidate)) windows.Add(candidate);
            return true;
        }, IntPtr.Zero);
        if (enumerated && !hasWindow && processes.Count == 1)
            return new(ClientActivity.Unknown, WindowlessPid: (int)processes.Single());
        IntPtr library = default;
        IntPtr hiddenLibrary = default;
        IntPtr player = default;
        bool uncertain = false;
        foreach (var window in windows)
        {
            bool visible = IsWindowVisible(window);
            if (!visible && HasLibraryCaption(window)) hiddenLibrary = window;
            try
            {
                var root = AutomationElement.FromHandle(window);
                if (root.FindFirst(TreeScope.Descendants, LibraryMarker) is not null)
                {
                    if (library == IntPtr.Zero || visible) library = window;
                }
                else if (visible && (window == knownPlayer ||
                    root.FindFirst(TreeScope.Descendants, SeekMarker) is not null &&
                    root.FindFirst(TreeScope.Descendants, PlayMarker) is not null))
                {
                    player = window;
                }
                else if (visible) uncertain = true;
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException
                or System.ComponentModel.Win32Exception) { if (visible) uncertain = true; }
        }
        if (library == IntPtr.Zero) library = hiddenLibrary;
        if (player != IntPtr.Zero) return new(ClientActivity.Playing, library, player);
        if (uncertain || library == IntPtr.Zero) return new(ClientActivity.Unknown, library);
        return new(ClientActivity.Library, library);
    }

    internal static bool IsClientSurface(IntPtr window)
    {
        if (!IsClientWindowClass(window)) return false;
        GetWindowThreadProcessId(window, out uint processId);
        if (processId == 0) return false;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private static bool IsClientWindowClass(IntPtr window)
    {
        var name = new StringBuilder(64);
        return GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "WinUIDesktopWin32WindowClass";
    }

    private static bool HasLibraryCaption(IntPtr window)
    {
        var caption = new StringBuilder(32);
        return GetWindowText(window, caption, caption.Capacity) > 0 && caption.ToString() == "网易爆米花";
    }

    private static bool InputQuiet() => LastInput() is uint input &&
        (!IsClientSurface(GetForegroundWindow()) || unchecked((uint)Environment.TickCount - input) >= 2_000);

    internal static string? ReadInterruption(ScanTrigger trigger, bool validWindow, uint? initialInput, uint? currentInput,
        bool clientForeground, bool placementChanged)
    {
        if (!validWindow) return "爆米花窗口已关闭或切换，稍后读取。";
        if (trigger == ScanTrigger.Manual) return null;
        if (initialInput is null || currentInput is null) return "暂时无法确认键鼠状态，稍后读取。";
        // WinUI can settle its window placement asynchronously after ShowWindow.
        if (currentInput == initialInput) return null;
        if (clientForeground) return "检测到爆米花前台有新的键鼠输入，稍后读取。";
        return placementChanged ? "爆米花窗口位置和键鼠状态已改变，稍后读取。" : null;
    }

    private static string? ViewInterruption(ScanTrigger trigger, IntPtr window, uint? input, WindowPlacement? expected = null)
    {
        var current = LastInput();
        bool changed = current != input;
        return ReadInterruption(trigger, window == IntPtr.Zero || IsWindow(window), input, current,
            changed && IsClientSurface(GetForegroundWindow()), changed && expected.HasValue && Placement(window) != expected);
    }

    private readonly record struct TabIdentity(string Id, string Name)
    {
        public static TabIdentity From(AutomationElement tab) => new(tab.Current.AutomationId, tab.Current.Name);
    }

    private static TabIdentity? SelectedTab(AutomationElement[] tabs)
    {
        var selected = tabs.Where(item => Selection(item)?.Current.IsSelected == true).Take(2).ToArray();
        if (selected.Length != 1) return null;
        var identity = TabIdentity.From(selected[0]);
        return tabs.Count(tab => TabIdentity.From(tab) == identity) == 1 ? identity : null;
    }

    private readonly record struct WindowState(WindowPlacement Placement, bool Visible, TabIdentity? Tab = null);
    private const int ShowMinimized = 2, ShowMinimizedWithoutActivation = 7;

    private static string? RestoreWindow(IntPtr window, WindowState original, TabIdentity? selectedByReader, bool restorePlacement = true)
    {
        if (!IsWindow(window) || InspectClient().Activity == ClientActivity.Playing) return null;
        string? problem = null;
        try
        {
            if (selectedByReader.HasValue && original.Tab.HasValue)
            {
                var tabs = Navigation(AutomationElement.FromHandle(window));
                TabIdentity? current = SelectedTab(tabs);
                if (current.HasValue && current != selectedByReader && current != original.Tab)
                {
                    restorePlacement = false;
                    return null;
                }
                var prior = tabs.Where(tab => TabIdentity.From(tab) == original.Tab).Take(2).ToArray();
                if (prior.Length == 1 && Selection(prior[0]) is { } selector)
                {
                    if (!selector.Current.IsSelected) selector.Select();
                    if (!selector.Current.IsSelected) problem = "爆米花未能确认已返回原标签页。";
                }
                else problem = "爆米花原标签页暂时无法恢复。";
            }
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException)
        { problem = "爆米花原标签页暂时无法恢复。"; }
        finally
        {
            // A changed selection belongs to the user, including its current window state.
            if (restorePlacement && IsWindow(window))
            {
                var placement = original.Placement;
                bool minimize = placement.Command == ShowMinimized;
                if (minimize && !IsIconic(window)) ShowWindow(window, ShowMinimizedWithoutActivation);
                // SetWindowPlacement may activate the window if given SW_SHOWMINIMIZED.
                if (minimize) placement.Command = ShowMinimizedWithoutActivation;
                if (Placement(window) != original.Placement && !SetWindowPlacement(window, ref placement))
                    problem = "爆米花原窗口位置暂时无法恢复。";
                if (!original.Visible) ShowWindow(window, 0); // SW_HIDE
            }
        }
        return problem;
    }

    private static string? CloseLaunched(Process process, ScanTrigger trigger, uint? input)
    {
        for (int i = 0; i <= 32 && !process.HasExited; i++)
        {
            var client = InspectClient(processOnly: process.Id);
            if (client.Activity == ClientActivity.Playing) return null;
            var library = client.Library;
            if (library == IntPtr.Zero && !DesktopAvailable())
            {
                // The UIA tree is unavailable on the lock screen, but we still own this process.
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out uint owner);
                    if (owner != process.Id || !IsClientWindowClass(window) || !HasLibraryCaption(window)) return true;
                    library = window;
                    return false;
                }, IntPtr.Zero);
            }
            if (ViewInterruption(trigger, library, input) is not null) return null;
            if (library != IntPtr.Zero)
            {
                PostMessage(library, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
                if (process.WaitForExit(4_000)) return null;
                return "已请求关闭临时打开的爆米花，进程仍在运行。";
            }
            if (i != 32) Thread.Sleep(250);
        }
        return process.HasExited ? null : "临时启动的爆米花未提供可关闭的窗口。";
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct NativePoint(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private record struct NativeBounds(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    private record struct WindowPlacement(int Length, int Flags, int Command, NativePoint Min, NativePoint Max, NativeBounds Bounds);

    private static WindowPlacement? Placement(IntPtr window)
    {
        var state = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        return GetWindowPlacement(window, ref state) ? state : null;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder caption, int max);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr window, ref WindowPlacement placement);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr window, ref WindowPlacement placement);
}
