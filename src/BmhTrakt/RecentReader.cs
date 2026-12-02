using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32;

namespace BmhTrakt;

internal sealed record ReadResult(bool Success, string Message, IReadOnlyList<RecentItem> Items, bool ActionableFailure = false);

internal sealed class RecentReader(Func<string?> configuredExe)
{
    private const string ProcessName = "BaoMiHua";
    private static readonly PropertyCondition Bars = new(AutomationElement.AutomationIdProperty, "progressBar");
    private static readonly PropertyCondition Grid = new(AutomationElement.AutomationIdProperty, "ImageGridView");

    public ReadResult Read(bool manual, CancellationToken stop, bool backgroundOnly = false)
    {
        if (!DesktopAvailable()) return Unavailable("桌面未解锁，等待下轮检查。");
        var window = Window();
        try
        {
            var input = LastInput();
            if (window != IntPtr.Zero && ReadPage(window, stop, () => DesktopAvailable() &&
                    (GetForegroundWindow() != window || LastInput() == input),
                    manual || GetForegroundWindow() != window) is { } background)
                return background;
            if (backgroundOnly) return Unavailable("后台未找到已打开的最近观看页面。");
            if (!manual && AutoBlackWait(AutoBlackScreen.Read()) is { } waiting)
                return Unavailable(waiting);
            return Recover(window, manual, stop);
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException
            or System.ComponentModel.Win32Exception)
        {
            return Unavailable("爆米花界面暂不可读，等待下轮检查。", actionable: true);
        }
    }

    private ReadResult Recover(IntPtr window, bool manual, CancellationToken stop)
    {
        var started = false;
        var wasMinimized = window != IntPtr.Zero && IsIconic(window);
        var wasHidden = window != IntPtr.Zero && !IsWindowVisible(window);
        var previousForeground = GetForegroundWindow();
        var initialInput = LastInput();
        bool CanRestore() => DesktopAvailable() && (manual || initialInput is not null && LastInput() == initialInput);
        string? WaitReason()
        {
            if (!DesktopAvailable()) return "桌面未解锁，等待下轮检查。";
            if (manual) return null;
            if (initialInput is null || LastInput() != initialInput) return "键鼠状态发生变化，已结束读取。";
            return AutoBlackWait(AutoBlackScreen.Read());
        }
        bool CanContinue() => WaitReason() is null;
        string? previousTab = null;
        try
        {
            if (window == IntPtr.Zero)
            {
                var exe = FindExecutable();
                if (exe is null) return Unavailable("找不到爆米花。请在设置中填写客户端路径。", actionable: true);
                if (WaitReason() is { } beforeLaunch) return Unavailable(beforeLaunch);
                using var process = Process.Start(new ProcessStartInfo(exe)
                    { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
                started = true;
                for (int i = 0; i < 32 && CanContinue() && window == IntPtr.Zero; i++)
                {
                    StopWait(stop, 250);
                    window = Window();
                }
                if (window == IntPtr.Zero)
                    return WaitReason() is { } interrupted ? Unavailable(interrupted)
                        : Unavailable("爆米花窗口尚未就绪。", actionable: true);
            }
            if (WaitReason() is { } beforeRestore) return Unavailable(beforeRestore);
            if (IsIconic(window) || !IsWindowVisible(window)) ShowWindow(window, 4);
            if (IsPlaybackWindow(window)) return Unavailable("检测到爆米花播放界面，等待下轮检查。");
            var root = AutomationElement.FromHandle(window);
            var nav = Navigation(root);
            previousTab = nav.FirstOrDefault(tab => Selection(tab)?.Current.IsSelected == true)?.Current.Name;
            var recent = nav.FirstOrDefault(tab => tab.Current.Name.Contains("最近观看", StringComparison.Ordinal));
            if (WaitReason() is { } beforeSelect) return Unavailable(beforeSelect);
            if (recent is null) return Unavailable("找不到最近观看入口。", actionable: true);
            if (Selection(recent) is { } selector && !selector.Current.IsSelected) selector.Select();
            for (int i = 0; i < 20 && CanContinue(); i++)
            {
                if (ReadPage(window, stop, CanContinue) is { Success: true } result && CanContinue()) return result;
                StopWait(stop, 250);
            }
            return WaitReason() is { } wait ? Unavailable(wait)
                : Unavailable("最近观看未能在本轮加载完成。", actionable: true);
        }
        finally
        {
            if (window != IntPtr.Zero && CanRestore())
            {
                try
                {
                    if (previousTab is not null && previousTab != "最近观看")
                    {
                        var prior = Navigation(AutomationElement.FromHandle(window))
                            .FirstOrDefault(tab => tab.Current.Name == previousTab);
                        if (prior is not null && Selection(prior) is { } selected && !selected.Current.IsSelected)
                            selected.Select();
                    }
                    if (started) PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    else if (wasMinimized) ShowWindow(window, 7);
                    else if (wasHidden) ShowWindow(window, 0);
                    if (previousForeground != IntPtr.Zero && GetForegroundWindow() == window && previousForeground != window)
                        SetForegroundWindow(previousForeground);
                }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException) { }
            }
        }
    }

    internal static string? AutoBlackWait(AutoBlackState state) => state switch
    {
        AutoBlackState.Black => null,
        AutoBlackState.Bright => "AutoBlack 当前亮屏，等待下轮检查。",
        _ => "暂时无法确认 AutoBlack 的黑屏状态，等待下轮检查。"
    };

    private static ReadResult? ReadPage(IntPtr window, CancellationToken stop, Func<bool> canRead, bool allowScroll = true)
    {
        var root = AutomationElement.FromHandle(window);
        var nav = Navigation(root);
        if (!nav.Any(item => item.Current.Name.Contains("最近观看", StringComparison.Ordinal) &&
                Selection(item)?.Current.IsSelected == true)) return null;
        var grid = root.FindFirst(TreeScope.Descendants, Grid);
        if (!canRead()) return null;
        if (grid is null)
        {
            var text = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>();
            return text.Any(label => label.Current.Name is "暂无观看记录" or "暂无最近观看")
                ? new(true, "最近观看列表为空。", Array.Empty<RecentItem>()) : null;
        }
        var entries = new Dictionary<string, RecentItem>();
        var scroll = grid.TryGetCurrentPattern(ScrollPattern.Pattern, out var value) ? (ScrollPattern)value : null;
        if (!allowScroll && scroll?.Current.VerticallyScrollable == true) return null;
        double originalScroll = scroll?.Current.VerticalScrollPercent ?? ScrollPattern.NoScroll;
        try
        {
            if (scroll?.Current.VerticallyScrollable == true && originalScroll > 0)
            {
                scroll.SetScrollPercent(ScrollPattern.NoScroll, 0);
                StopWait(stop, 200);
            }
            for (var page = 0; page < 60 && canRead(); page++)
            {
                stop.ThrowIfCancellationRequested();
                ReadCards(grid, entries);
                if (scroll?.Current.VerticallyScrollable != true) return Result(entries);
                var position = scroll.Current.VerticalScrollPercent;
                if (position >= 99.99)
                {
                    StopWait(stop, 550);
                    if (!canRead()) return null;
                    if (ReadCards(grid, entries) == 0 && scroll.Current.VerticalScrollPercent >= 99.99)
                    {
                        return Result(entries);
                    }
                    if (scroll.Current.VerticalScrollPercent >= 99.99) continue;
                }
                scroll.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement);
                StopWait(stop, 250);
            }
            return null;
        }
        finally
        {
            if (canRead() && originalScroll >= 0 && scroll?.Current.VerticallyScrollable == true &&
                Math.Abs(scroll.Current.VerticalScrollPercent - originalScroll) > 0.001)
                scroll.SetScrollPercent(ScrollPattern.NoScroll, originalScroll);
        }
    }

    private static ReadResult? Result(Dictionary<string, RecentItem> entries) => entries.Count == 0
        ? null : new(true, $"读到 {entries.Count} 条最近观看记录。", entries.Values.ToArray());

    private static int ReadCards(AutomationElement grid, Dictionary<string, RecentItem> entries)
    {
        int before = entries.Count;
        foreach (AutomationElement row in grid.FindAll(TreeScope.Children, Condition.TrueCondition))
        {
            var bar = row.FindFirst(TreeScope.Descendants, Bars);
            if (bar is null || !bar.TryGetCurrentPattern(RangeValuePattern.Pattern, out var pattern)) continue;
            var range = ((RangeValuePattern)pattern).Current;
            if (range.Maximum <= range.Minimum) continue;
            var labels = row.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)).Cast<AutomationElement>();
            var entry = RecentCaption.Parse(labels.Select(node => node.Current.Name),
                100 * (range.Value - range.Minimum) / (range.Maximum - range.Minimum));
            if (entry is not null) entries.TryAdd(entry.Key, entry);
        }
        return entries.Count - before;
    }

    private static AutomationElement[] Navigation(AutomationElement root)
    {
        var pane = root.FindFirst(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.AutomationIdProperty, "MenuItemsScrollViewer"));
        return pane?.FindAll(TreeScope.Descendants, new PropertyCondition(
            AutomationElement.ControlTypeProperty, ControlType.ListItem)).Cast<AutomationElement>().ToArray()
            ?? Array.Empty<AutomationElement>();
    }

    private static SelectionItemPattern? Selection(AutomationElement element) =>
        element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) ? (SelectionItemPattern)pattern : null;

    private static bool IsPlaybackWindow(IntPtr window)
    {
        var root = AutomationElement.FromHandle(window);
        var nav = Navigation(root);
        if (nav.Length == 0) return true;
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                if (EnumWindows((candidate, _) =>
                {
                    GetWindowThreadProcessId(candidate, out var owner);
                    return candidate == window || owner != process.Id || !IsWindowVisible(candidate) ||
                        GetWindowTextLength(candidate) == 0;
                }, IntPtr.Zero) == false) return true;
            }
        }
        return false;
    }

    private string? FindExecutable()
    {
        var configured = configuredExe();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                try { if (process.MainModule?.FileName is { } path) return path; }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var key = root.OpenSubKey(uninstall);
            foreach (var name in key?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var entry = key!.OpenSubKey(name);
                if (entry?.GetValue("DisplayName") is not string title ||
                    !title.Contains("爆米花", StringComparison.Ordinal) && !title.Contains(ProcessName, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.GetValue("InstallLocation") is string location)
                {
                    var path = Path.Combine(location.Trim('"'), ProcessName + ".exe");
                    if (File.Exists(path)) return path;
                }
                if (entry.GetValue("DisplayIcon") is string icon)
                {
                    var path = icon.Split(',')[0].Trim('"');
                    if (path.EndsWith("BaoMiHua.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
                }
            }
        }
        return new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Netease", ProcessName, ProcessName + ".exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", ProcessName, ProcessName + ".exe")
        }.FirstOrDefault(File.Exists);
    }

    private static IntPtr Window()
    {
        foreach (var process in Process.GetProcessesByName(ProcessName))
        {
            using (process)
            {
                if (process.MainWindowHandle != IntPtr.Zero) return process.MainWindowHandle;
                var found = IntPtr.Zero;
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out var owner);
                    if (owner != process.Id || GetWindowTextLength(window) == 0) return true;
                    found = window;
                    return false;
                }, IntPtr.Zero);
                if (found != IntPtr.Zero) return found;
            }
        }
        return IntPtr.Zero;
    }

    private static ReadResult Unavailable(string message, bool actionable = false) =>
        new(false, message, Array.Empty<RecentItem>(), actionable);
    private static void StopWait(CancellationToken stop, int milliseconds)
    {
        if (stop.WaitHandle.WaitOne(milliseconds)) stop.ThrowIfCancellationRequested();
    }

    private static bool DesktopAvailable()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformation(desktop, 2, name, name.Capacity * sizeof(char), out _) &&
                name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputInfo { public uint Size; public uint Tick; }
    private static uint? LastInput()
    {
        var info = new InputInfo { Size = (uint)Marshal.SizeOf<InputInfo>() };
        return GetLastInputInfo(ref info) ? info.Tick : null;
    }
    private delegate bool EnumWindowProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowProc callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref InputInfo info);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int bytes, out int required);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr window, uint msg, IntPtr wparam, IntPtr lparam);
}
