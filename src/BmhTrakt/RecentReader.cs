using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Microsoft.Win32;

namespace BmhTrakt;

internal sealed record ReadResult(bool Success, string Message, IReadOnlyList<RecentItem> Items, bool ActionableFailure = false);

internal interface IRecentSource
{
    IDisposable? BeginManualScan(CancellationToken stop) => null;
    ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false);
    Task<VerifiedResume> WriteResumeAsync(CloudPause cloud, ScanTrigger trigger,
        Func<CancellationToken, Task<string[]>> aliases, Func<bool> live, Action opening,
        uint? input, CancellationToken stop);
}

internal sealed partial class RecentReader(Func<string?> configuredExe) : IRecentSource
{
    private const string ProcessName = "BaoMiHua";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);
    private static readonly PropertyCondition Bars = new(AutomationElement.AutomationIdProperty, "progressBar");
    private static readonly PropertyCondition Grid = new(AutomationElement.AutomationIdProperty, "ImageGridView");

    private sealed class TemporaryClient(Process process, uint? input) : IDisposable
    {
        public bool Running => !process.HasExited;

        public void Dispose()
        {
            try { CloseLaunched(process, ScanTrigger.Manual, input); }
            finally { process.Dispose(); }
        }
    }

    // A single-instance launch can wake the old client, exit, or outlive the old process.
    // Only the process returned by our own launch may be closed after the scan.
    internal sealed class ManualStartup(int? existingWindowlessPid)
    {
        private TimeSpan? aloneSince;
        private bool activationTried, coldStarted;

        public bool ShouldLaunch(ClientSnapshot client, TimeSpan elapsed, bool launchRunning)
        {
            if (coldStarted) return false;
            if (!launchRunning && client.Activity == ClientActivity.Closed)
            {
                coldStarted = true;
                return true;
            }
            if (launchRunning || client.Activity != ClientActivity.Unknown ||
                existingWindowlessPid is null || client.WindowlessPid != existingWindowlessPid)
            {
                aloneSince = null;
                return false;
            }
            aloneSince ??= elapsed;
            if (elapsed - aloneSince < TimeSpan.FromSeconds(3)) return false;
            if (activationTried)
                throw new InvalidOperationException($"爆米花后台进程（PID {existingWindowlessPid}）仍在运行，重新打开后没有窗口。请完全退出爆米花后重试。");
            activationTried = true;
            aloneSince = null;
            return true;
        }
    }

    private static int? ExistingWindowlessProcess(ClientSnapshot client)
    {
        if (client.WindowlessPid is not int pid) return null;
        try
        {
            using var process = Process.GetProcessById(pid);
            // Leave a client still within its normal startup window alone.
            return DateTime.UtcNow - process.StartTime.ToUniversalTime() >= StartupTimeout ? pid : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    public IDisposable? BeginManualScan(CancellationToken stop)
    {
        if (!DesktopAvailable()) return null;
        var startup = new ManualStartup(ExistingWindowlessProcess(InspectClient()));
        TemporaryClient? temporary = null;
        try
        {
            var elapsed = Stopwatch.StartNew();
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                if (!DesktopAvailable()) throw new InvalidOperationException("桌面已锁定。");
                var client = InspectClient();
                if (client.Activity == ClientActivity.Playing) return temporary;
                if (client.Activity == ClientActivity.Library)
                {
                    try
                    {
                        var tabs = Navigation(AutomationElement.FromHandle(client.Library));
                        if (SelectedTab(tabs) is not null && tabs.Any(tab => tab.Current.Name == "最近观看"))
                            return temporary;
                    }
                    catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException) { }
                }
                if (elapsed.Elapsed >= StartupTimeout)
                    throw new TimeoutException("已等待两分钟，爆米花仍未提供可读取的媒体库窗口。");
                if (startup.ShouldLaunch(client, elapsed.Elapsed, temporary?.Running == true))
                {
                    temporary?.Dispose();
                    temporary = null;
                    var exe = FindExecutable() ?? throw new InvalidOperationException("找不到爆米花。请在设置中填写客户端路径。");
                    var input = LastInput();
                    var process = Process.Start(new ProcessStartInfo(exe)
                        { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)!, WindowStyle = ProcessWindowStyle.Hidden })
                        ?? throw new InvalidOperationException("未能启动爆米花。");
                    temporary = new(process, input);
                }
                StopWait(stop, 250);
            }
        }
        catch
        {
            temporary?.Dispose();
            throw;
        }
    }

    public ReadResult Read(ScanTrigger trigger, CancellationToken stop, bool backgroundOnly = false)
    {
        if (!DesktopAvailable()) return Unavailable("桌面未解锁，等待下轮检查。");
        try
        {
            if (trigger == ScanTrigger.PlaybackExit && !InputQuiet()) return Unavailable("正在操作爆米花，稍后同步。");
            var client = InspectClient();
            if (client.Activity == ClientActivity.Playing) return Unavailable("检测到爆米花播放界面，等待播放退出。");
            var window = client.Library;
            var input = LastInput();
            bool CanRestoreScroll() => ViewInterruption(trigger, window, input) is null;
            if (window != IntPtr.Zero && IsWindowVisible(window) && ReadPage(window, stop, () => DesktopAvailable() &&
                    CanRestoreScroll() && (trigger != ScanTrigger.Scheduled || LastInput() == input || GetForegroundWindow() != window),
                    CanRestoreScroll, trigger != ScanTrigger.Scheduled || GetForegroundWindow() != window) is { } background)
                return InspectClient().Activity == ClientActivity.Library
                    ? background : Unavailable("爆米花窗口有变化，稍后读取。");
            if (backgroundOnly) return Unavailable("后台未找到已打开的最近观看页面。");
            if (trigger == ScanTrigger.Scheduled && AutoBlackWait(AutoBlackScreen.Read()) is { } waiting)
                return Unavailable(waiting);
            if (client.Activity == ClientActivity.Unknown) return Unavailable("爆米花窗口暂未就绪，稍后读取。");
            return Recover(client, trigger, input, stop);
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException
            or System.ComponentModel.Win32Exception)
        {
            return Unavailable("爆米花界面暂不可读，等待下轮检查。", actionable: true);
        }
    }

    private ReadResult Recover(ClientSnapshot client, ScanTrigger trigger, uint? initialInput, CancellationToken stop)
    {
        var window = client.Library;
        var previousForeground = GetForegroundWindow();
        WindowState? saved = null;
        WindowPlacement? temporaryPlacement = null;
        Process? launched = null;
        TabIdentity? recentTab = null;
        bool changedTab = false;
        bool changedVisibility = false;
        bool MayRestoreView() => ViewInterruption(trigger, window, initialInput, temporaryPlacement) is null;

        string? WaitReason()
        {
            if (!DesktopAvailable()) return "桌面未解锁，等待下轮检查。";
            if (ViewInterruption(trigger, window, initialInput, temporaryPlacement) is { } interruption) return interruption;
            if (trigger == ScanTrigger.Scheduled)
            {
                if (initialInput is null || LastInput() != initialInput) return "键鼠状态发生变化，已结束读取。";
                return AutoBlackWait(AutoBlackScreen.Read());
            }
            return null;
        }

        ReadResult ReadTemporarily()
        {
            stop.ThrowIfCancellationRequested();
            if (window == IntPtr.Zero)
            {
                var exe = FindExecutable();
                if (exe is null) return Unavailable("找不到爆米花。请在设置中填写客户端路径。", actionable: true);
                if (WaitReason() is { } beforeLaunch) return Unavailable(beforeLaunch);
                if (InspectClient().Activity != ClientActivity.Closed)
                    return Unavailable("爆米花已打开，稍后读取。");
                launched = Process.Start(new ProcessStartInfo(exe)
                    { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)!, WindowStyle = ProcessWindowStyle.Hidden });
                if (launched is null) return Unavailable("未能启动爆米花。", actionable: true);
                for (int i = 0; i < 32 && window == IntPtr.Zero && WaitReason() is null && !launched.HasExited; i++)
                {
                    StopWait(stop, 250);
                    window = InspectClient(processOnly: launched.Id).Library;
                }
                if (window == IntPtr.Zero)
                    return WaitReason() is { } interrupted ? Unavailable(interrupted)
                        : Unavailable("爆米花窗口尚未就绪。", actionable: true);
            }
            if (WaitReason() is { } beforeRestore) return Unavailable(beforeRestore);
            if (InspectClient().Activity != ClientActivity.Library)
                return Unavailable("爆米花窗口有变化，稍后读取。");
            if (launched is null)
            {
                if (Placement(window) is not { } placement)
                    return Unavailable("暂时无法确认爆米花原窗口位置，稍后读取。");
                saved = new(placement, IsWindowVisible(window));
                temporaryPlacement = placement;
            }
            if (WaitReason() is { } beforeSelect) return Unavailable(beforeSelect);
            if (IsIconic(window) || !IsWindowVisible(window))
            {
                changedVisibility = true;
                ShowWindow(window, 4); // SW_SHOWNOACTIVATE
                temporaryPlacement = Placement(window);
            }
            var nav = Navigation(AutomationElement.FromHandle(window));
            for (var attempt = 0; nav.Length == 0 && attempt < 12 && WaitReason() is null; attempt++)
            {
                StopWait(stop, 150);
                nav = Navigation(AutomationElement.FromHandle(window));
            }
            if (saved is { } original)
            {
                var prior = SelectedTab(nav);
                if (prior is null) return Unavailable("暂时无法确认爆米花原标签页，稍后读取。");
                saved = original with { Tab = prior };
            }
            var recent = nav.SingleOrDefault(tab => tab.Current.Name == "最近观看");
            if (recent is null || Selection(recent) is not { } selector)
                return Unavailable("找不到最近观看入口。", actionable: true);
            recentTab = TabIdentity.From(recent);
            if (WaitReason() is { } beforeChangingTab) return Unavailable(beforeChangingTab);
            if (InspectClient().Activity != ClientActivity.Library)
                return Unavailable("爆米花窗口有变化，稍后读取。");
            if (!selector.Current.IsSelected)
            {
                changedTab = true;
                selector.Select();
            }
            bool CanContinue() => WaitReason() is null && InspectClient().Activity == ClientActivity.Library;
            var loading = Stopwatch.StartNew();
            var loadTimeout = trigger == ScanTrigger.Manual ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(5);
            while (CanContinue() && loading.Elapsed < loadTimeout)
            {
                if (trigger == ScanTrigger.Manual && !selector.Current.IsSelected) selector.Select();
                if (ReadPage(window, stop, () => WaitReason() is null, MayRestoreView) is { Success: true } result
                    && CanContinue()) return result;
                StopWait(stop, 250);
            }
            if (WaitReason() is { } wait) return Unavailable(wait);
            return InspectClient().Activity == ClientActivity.Library
                ? Unavailable("最近观看未能在本轮加载完成。", actionable: true)
                : Unavailable("爆米花窗口有变化，稍后读取。");
        }

        string? restoreIssue = null;
        ReadResult read;
        try { read = ReadTemporarily(); }
        finally
        {
            try
            {
                if (launched is not null)
                    restoreIssue = CloseLaunched(launched, trigger, initialInput);
                else if (saved is { } original && MayRestoreView())
                    restoreIssue = RestoreWindow(window, original, changedTab ? recentTab : null, changedVisibility);
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or COMException
                or System.ComponentModel.Win32Exception)
            {
                restoreIssue = "爆米花原窗口状态暂时无法确认。";
            }
            finally
            {
                launched?.Dispose();
                if (previousForeground != IntPtr.Zero && GetForegroundWindow() == window
                    && previousForeground != window && LastInput() == initialInput)
                    SetForegroundWindow(previousForeground);
            }
        }
        return restoreIssue is null ? read : read with { Message = read.Message + " " + restoreIssue, ActionableFailure = true };
    }

    internal static string? AutoBlackWait(AutoBlackState state) => state switch
    {
        AutoBlackState.Black => null,
        AutoBlackState.Bright => "AutoBlack 当前亮屏，等待下轮检查。",
        _ => "暂时无法确认 AutoBlack 的黑屏状态，等待下轮检查。"
    };

    private static ReadResult? ReadPage(IntPtr window, CancellationToken stop, Func<bool> canRead,
        Func<bool> canRestore, bool allowScroll = true)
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
                if (!nav.Any(item => item.Current.Name == "最近观看" && Selection(item)?.Current.IsSelected == true))
                    return null;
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
            if (canRestore() && originalScroll >= 0 && scroll?.Current.VerticallyScrollable == true &&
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

    private string? FindExecutable()
    {
        var configured = configuredExe();
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        // A windowless process with the same name is not a trusted source for a launch path.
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
