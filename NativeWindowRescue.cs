using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopLayoutVault;

internal interface IWindowSystem : IDisposable
{
    IReadOnlyList<MonitorState> GetMonitors();
    IReadOnlyList<WindowInspectInfo> EnumerateTopLevelWindows();
    WindowInspectInfo? InspectWindow(nint handle, IReadOnlyList<MonitorState>? monitors = null, bool fastSkipIneligible = false);
    bool IsWindowAlive(nint handle);
    bool IsForegroundFullscreenGame(IReadOnlyList<MonitorState> monitors);
    bool TryGetForegroundWindowBounds(out nint handle, out WinRect windowRect, out bool isZoomed, out bool isIconic);
    WindowRescueAttempt RescueWindow(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool activate,
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings settings);
    WindowRescueAttempt RestoreWindowPlacement(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool targetMaximized,
        bool preserveMinimized,
        bool activate,
        IReadOnlyList<MonitorState> monitors);
    bool StartMonitoring(
        Action<nint, string> onWindowActivated,
        Action<nint, bool> onWindowLocationChanged,
        Action<string> onEnvironmentChanged,
        Action onHotkeyPressed);
    void StopMonitoring();
    HotkeyState ApplyHotkey(WindowHotkey hotkey);
}

/// <summary>
/// Documented Win32/DWM/WTS interop for detecting and rescuing invisible/collapsed/drifted windows.
/// Uses ONLY low-frequency system WinEvent hooks (NO global EVENT_OBJECT_LOCATIONCHANGE storm),
/// bounded non-blocking cross-process window moves (SendMessageTimeoutW + SWP_ASYNCWINDOWPOS + bounded SetWindowPlacement),
/// and zero-blocking WndProc dispatch via PostMessageW.
/// </summary>
internal sealed class Win32WindowSystem : IWindowSystem
{
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const uint GwOwner = 4;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpAsyncWindowPos = 0x4000;
    private const int WpfRestoreToMaximized = 0x0002;
    private const uint WmNull = 0x0000;
    private const uint SmtoBlock = 0x0001;
    private const uint SmtoAbortIfHung = 0x0002;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidWindowHandle = 1400;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const int ErrorTimeout = 1460;
    private const uint ProbeTimeoutMs = 150;
    private const uint FenceTimeoutMs = 300;
    private const int PlacementTimeoutMs = 600;
    private const int MaxInFlightPlacements = 8;

    private const uint EventSystemForeground = 0x0003;
    private const uint EventSystemMoveSizeEnd = 0x000B;
    private const uint EventSystemMinimizeEnd = 0x0017;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const long MonitorCacheTtlMs = 5000;

    private static int inFlightPlacementCount;
    private static readonly ConcurrentDictionary<nint, byte> inFlightPlacementHandles = new();

    private readonly WinEventDelegate winEventCallback;
    private Action<nint, string>? onWindowActivated;
    private Action<nint, bool>? onWindowLocationChanged;
    private Action<string>? onEnvironmentChanged;
    private Action? onHotkeyPressed;
    private nint foregroundHook;
    private nint minimizeEndHook;
    private nint moveSizeEndHook;
    private nint lastForegroundHandle;
    private uint lastForegroundPid;
    private WinRect lastForegroundRect;
    private bool lastForegroundZoomed;
    private RescueMessageSink? messageSink;
    private IReadOnlyList<MonitorState>? cachedMonitors;
    private long cachedMonitorsTick;
    private bool disposed;

    public Win32WindowSystem()
    {
        winEventCallback = OnWinEvent;
    }

    /// <summary>Reads monitor bounds, work areas, and effective DPI via EnumDisplayMonitors + GetMonitorInfo + GetDpiForMonitor (zero CreateWindowEx).</summary>
    public IReadOnlyList<MonitorState> GetMonitors()
    {
        long now = Environment.TickCount64;
        if (cachedMonitors is { Count: > 0 } && now - cachedMonitorsTick < MonitorCacheTtlMs)
            return cachedMonitors;

        var list = QueryMonitorsLightweight();
        if (list.Count > 0)
        {
            cachedMonitors = list;
            cachedMonitorsTick = now;
            return list;
        }
        return Array.Empty<MonitorState>();
    }

    public void InvalidateMonitorCache()
    {
        cachedMonitors = null;
        cachedMonitorsTick = 0;
    }

    public IReadOnlyList<WindowInspectInfo> EnumerateTopLevelWindows()
    {
        var monitors = GetMonitors();
        var handles = new List<nint>(64);
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd)) return true;
            nint style = GetWindowLongPtrCompat(hwnd, GwlStyle);
            if (((long)style & WindowRescueEvaluator.WsChild) != 0) return true;
            handles.Add(hwnd);
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);

        var pidNameCache = new Dictionary<uint, string>(64);
        var result = new List<WindowInspectInfo>(handles.Count);
        foreach (nint handle in handles)
        {
            if (InspectWindowCore(handle, monitors, fastSkipIneligible: false, pidNameCache) is { } info)
                result.Add(info);
        }
        return result;
    }

    public WindowInspectInfo? InspectWindow(nint handle, IReadOnlyList<MonitorState>? monitors = null, bool fastSkipIneligible = false)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return null;
        return InspectWindowCore(handle, monitors ?? GetMonitors(), fastSkipIneligible, pidNameCache: null);
    }

    public bool IsWindowAlive(nint handle) => handle != IntPtr.Zero && IsWindow(handle);

    public bool TryGetForegroundWindowBounds(out nint handle, out WinRect windowRect, out bool isZoomed, out bool isIconic)
    {
        handle = IntPtr.Zero;
        windowRect = default;
        isZoomed = false;
        isIconic = false;

        nint fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || !IsWindow(fg) || !IsWindowVisible(fg))
            return false;

        _ = GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId)
            return false;

        isIconic = IsIconic(fg);
        isZoomed = IsZoomed(fg);
        if (!GetWindowRect(fg, out NativeRect rect))
            return false;

        handle = fg;
        windowRect = new WinRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return true;
    }

    public bool IsForegroundFullscreenGame(IReadOnlyList<MonitorState> monitors)
    {
        try
        {
            if (SHQueryUserNotificationState(out int state) == 0
                && state is 2 /* QUNS_BUSY */ or 3 /* QUNS_RUNNING_D3D_FULL_SCREEN */)
                return true;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        nint fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || !IsWindow(fg) || !IsWindowVisible(fg) || IsIconic(fg) || IsZoomed(fg))
            return false;

        _ = GetWindowThreadProcessId(fg, out uint pid);
        if (pid == (uint)Environment.ProcessId) return false;

        string cls = ReadClassName(fg);
        if (WindowRescueEvaluator.IsBuiltInProtectedClass(cls)) return false;

        if (!GetWindowRect(fg, out NativeRect rect)) return false;
        var winRect = new WinRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return WindowRescueEvaluator.IsFullscreenBounds(winRect, monitors);
    }

    public WindowRescueAttempt RescueWindow(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool activate,
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings settings)
    {
        nint hwnd = window.Handle;
        if (!ProbeWindowResponsive(hwnd, ProbeTimeoutMs, window.WindowRect, out WindowRescueAttempt? probeFailure))
            return probeFailure!;

        // Step 1: Bounded SetWindowPlacement clears -32000 normal coordinates using the target monitor's workspace offset.
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement))
        {
            int err = Marshal.GetLastWin32Error();
            return BuildErrorAttempt(err, window.WindowRect, "读取窗口位置状态失败");
        }

        WinRect workspaceTarget = WindowRescueEvaluator.ToWorkspaceRect(targetScreenRect, monitors);
        placement.Flags = 0;
        placement.ShowCmd = activate ? WindowRescueEvaluator.SwShowNormal : WindowRescueEvaluator.SwShowNoActivate;
        placement.NormalPosition = new NativeRect
        {
            Left = workspaceTarget.Left,
            Top = workspaceTarget.Top,
            Right = workspaceTarget.Right,
            Bottom = workspaceTarget.Bottom
        };

        if (!TrySetWindowPlacementBounded(hwnd, placement, PlacementTimeoutMs, out int wpErr, out bool wpTimedOut))
        {
            return wpTimedOut
                ? BuildHungAttempt(window.WindowRect, "SetWindowPlacement 响应超时，已跳过以防界面卡死。")
                : BuildErrorAttempt(wpErr, window.WindowRect, "SetWindowPlacement 写入正常位置失败");
        }

        // Step 2: Async SetWindowPos + bounded WM_NULL fence prevents cross-process deadlock on hung target windows.
        uint flags = SwpNoZOrder | SwpFrameChanged | SwpShowWindow | SwpAsyncWindowPos | (activate ? 0u : SwpNoActivate);
        if (!SetWindowPos(hwnd, IntPtr.Zero, targetScreenRect.Left, targetScreenRect.Top,
            targetScreenRect.Width, targetScreenRect.Height, flags))
        {
            int err = Marshal.GetLastWin32Error();
            return BuildErrorAttempt(err, window.WindowRect, "SetWindowPos 移动窗口失败");
        }

        if (!WaitAsyncMoveFence(hwnd, FenceTimeoutMs, window.WindowRect, out WindowRescueAttempt? fenceFailure))
            return fenceFailure!;

        // Step 3: Read back GetWindowRect + GetWindowPlacement (with up to 2x12ms bounded convergence for SWP_ASYNCWINDOWPOS).
        WaitForRectConvergence(hwnd, monitors,
            w => WindowRescueEvaluator.EvaluateAnomaly(w, settings, monitors, out _) == WindowAnomalyKind.None,
            out WindowInspectInfo? after);
        if (after is null)
            return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在移动后已关闭。");

        WindowAnomalyKind remaining = WindowRescueEvaluator.EvaluateAnomaly(after, settings, monitors, out string afterReason);
        if (remaining != WindowAnomalyKind.None)
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.VerificationFailed,
                after.WindowRect,
                0,
                $"已执行拉回但回读仍处于异常（{afterReason}）。可能目标进程无响应或拒绝调整。");
        }

        return new WindowRescueAttempt(
            WindowRescueOutcome.Rescued,
            after.WindowRect,
            0,
            $"已安全召回至 {after.WindowRect.FormatCompact()}。");
    }

    public WindowRescueAttempt RestoreWindowPlacement(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool targetMaximized,
        bool preserveMinimized,
        bool activate,
        IReadOnlyList<MonitorState> monitors)
    {
        nint hwnd = window.Handle;
        WinRect fallbackRect = preserveMinimized ? window.NormalRect : window.WindowRect;
        if (!ProbeWindowResponsive(hwnd, ProbeTimeoutMs, fallbackRect, out WindowRescueAttempt? probeFailure))
            return probeFailure!;

        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(hwnd, ref placement))
        {
            int err = Marshal.GetLastWin32Error();
            return BuildErrorAttempt(err, fallbackRect, "读取窗口位置状态失败");
        }

        WinRect workspaceTarget = WindowRescueEvaluator.ToWorkspaceRect(targetScreenRect, monitors);
        placement.NormalPosition = new NativeRect
        {
            Left = workspaceTarget.Left,
            Top = workspaceTarget.Top,
            Right = workspaceTarget.Right,
            Bottom = workspaceTarget.Bottom
        };

        // 1. Minimized window: update NormalPosition using SW_SHOWMINNOACTIVE (7) so it NEVER pops up or steals focus.
        if (preserveMinimized)
        {
            placement.ShowCmd = WindowRescueEvaluator.SwShowMinNoActive;
            placement.Flags = targetMaximized ? WpfRestoreToMaximized : 0;
            if (!TrySetWindowPlacementBounded(hwnd, placement, PlacementTimeoutMs, out int err, out bool timedOut))
            {
                return timedOut
                    ? BuildHungAttempt(window.NormalRect, "更新最小化窗口还原位置响应超时，已跳过以防卡死。")
                    : BuildErrorAttempt(err, window.NormalRect, "更新最小化窗口还原位置失败");
            }
            WindowInspectInfo? afterMin = InspectWindowCore(hwnd, monitors, fastSkipIneligible: false, pidNameCache: null);
            if (afterMin is null)
                return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在归位后已关闭。");
            return new WindowRescueAttempt(
                WindowRescueOutcome.Rescued,
                afterMin.NormalRect,
                0,
                $"已静默修正最小化窗口还原位置至 {afterMin.NormalRect.FormatCompact()}（保持最小化不抢焦点）。");
        }

        // 2. Maximized target: relocate onto targetMon cleanly (unmaximizing first if currently maximized on a DIFFERENT monitor),
        // and NEVER steal foreground focus when activate == false.
        if (targetMaximized)
        {
            MonitorState targetMon = WindowRescueEvaluator.FindPlacementMonitor(targetScreenRect, monitors);
            MonitorState currentMon = WindowRescueEvaluator.FindPlacementMonitor(window.WindowRect, monitors);
            WinRect targetWork = WinRect.FromRectangle(targetMon.GetEffectiveWorkArea());
            bool wrongMonitorWhileZoomed = window.IsZoomed && !WindowPositionEvaluator.SameMonitorGeometry(currentMon, targetMon);

            if (wrongMonitorWhileZoomed || !activate)
            {
                placement.Flags = 0;
                placement.ShowCmd = WindowRescueEvaluator.SwShowNoActivate;
                if (!TrySetWindowPlacementBounded(hwnd, placement, PlacementTimeoutMs, out int err, out bool timedOut))
                {
                    return timedOut
                        ? BuildHungAttempt(window.WindowRect, "移回目标屏幕前 SetWindowPlacement 超时。")
                        : BuildErrorAttempt(err, window.WindowRect, "移回目标屏幕前写入位置失败");
                }
                WinRect moveRect = activate ? targetScreenRect : targetWork;
                if (!SetWindowPos(hwnd, IntPtr.Zero, moveRect.Left, moveRect.Top, moveRect.Width, moveRect.Height,
                    SwpNoZOrder | SwpNoActivate | SwpFrameChanged | SwpShowWindow | SwpAsyncWindowPos))
                {
                    int errPos = Marshal.GetLastWin32Error();
                    return BuildErrorAttempt(errPos, window.WindowRect, "跨屏移回目标显示器失败");
                }
                if (!WaitAsyncMoveFence(hwnd, FenceTimeoutMs, window.WindowRect, out WindowRescueAttempt? fenceFail))
                    return fenceFail!;
            }

            nint foreground = GetForegroundWindow();
            bool safeToMaximize = activate || foreground == IntPtr.Zero || foreground == hwnd;
            if (!safeToMaximize)
            {
                WaitForRectConvergence(hwnd, monitors,
                    w => WindowPositionEvaluator.SameMonitorGeometry(WindowRescueEvaluator.FindPlacementMonitor(w.WindowRect, monitors), targetMon),
                    out WindowInspectInfo? afterBg);
                if (afterBg is null)
                    return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在归位后已关闭。");
                MonitorState afterBgMon = WindowRescueEvaluator.FindPlacementMonitor(afterBg.WindowRect, monitors);
                if (!WindowPositionEvaluator.SameMonitorGeometry(afterBgMon, targetMon))
                    return new WindowRescueAttempt(WindowRescueOutcome.VerificationFailed, afterBg.WindowRect, 0, "后台跨屏归位后窗口未落入目标显示器。");
                return new WindowRescueAttempt(
                    WindowRescueOutcome.Rescued,
                    afterBg.WindowRect,
                    0,
                    $"已静默移回目标屏幕工作区（{afterBg.WindowRect.FormatCompact()}，防抢焦点未切换前台）。");
            }

            placement.Flags = 0;
            placement.ShowCmd = WindowRescueEvaluator.SwShowMaximized;
            if (!TrySetWindowPlacementBounded(hwnd, placement, PlacementTimeoutMs, out int maxErr, out bool maxTimedOut))
            {
                return maxTimedOut
                    ? BuildHungAttempt(window.WindowRect, "恢复最大化窗口响应超时。")
                    : BuildErrorAttempt(maxErr, window.WindowRect, "恢复最大化窗口失败");
            }
            if (!WaitAsyncMoveFence(hwnd, FenceTimeoutMs, window.WindowRect, out WindowRescueAttempt? maxFenceFail))
                return maxFenceFail!;

            WaitForRectConvergence(hwnd, monitors,
                w => w.IsZoomed && WindowPositionEvaluator.SameMonitorGeometry(WindowRescueEvaluator.FindPlacementMonitor(w.WindowRect, monitors), targetMon),
                out WindowInspectInfo? afterMax);
            if (afterMax is null)
                return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在归位后已关闭。");
            MonitorState afterMon = WindowRescueEvaluator.FindPlacementMonitor(afterMax.WindowRect, monitors);
            if (!afterMax.IsZoomed || !WindowPositionEvaluator.SameMonitorGeometry(afterMon, targetMon))
                return new WindowRescueAttempt(WindowRescueOutcome.VerificationFailed, afterMax.WindowRect, 0, "回读校验未通过：窗口未在目标显示器保持最大化状态。");
            return new WindowRescueAttempt(
                WindowRescueOutcome.Rescued,
                afterMax.WindowRect,
                0,
                $"已恢复至目标屏幕并最大化（{afterMax.WindowRect.FormatCompact()}）。");
        }

        // 3. Normal window: SW_SHOWNOACTIVATE when !activate + async SetWindowPos + bounded fence (+ up to 1 compensation pass if deviation > 4px).
        bool isFixedSize = ((long)window.Style & WindowRescueEvaluator.WsThickFrame) == 0;
        placement.Flags = 0;
        placement.ShowCmd = activate ? WindowRescueEvaluator.SwShowNormal : WindowRescueEvaluator.SwShowNoActivate;
        if (!TrySetWindowPlacementBounded(hwnd, placement, PlacementTimeoutMs, out int normErr, out bool normTimedOut))
        {
            return normTimedOut
                ? BuildHungAttempt(window.WindowRect, "SetWindowPlacement 归位响应超时。")
                : BuildErrorAttempt(normErr, window.WindowRect, "SetWindowPlacement 写入归位坐标失败");
        }

        uint flags = SwpNoZOrder | SwpFrameChanged | SwpShowWindow | SwpAsyncWindowPos
            | (activate ? 0u : SwpNoActivate)
            | (isFixedSize ? SwpNoSize : 0u);
        if (!SetWindowPos(hwnd, IntPtr.Zero, targetScreenRect.Left, targetScreenRect.Top,
            targetScreenRect.Width, targetScreenRect.Height, flags))
        {
            int err = Marshal.GetLastWin32Error();
            return BuildErrorAttempt(err, window.WindowRect, "SetWindowPos 归位窗口失败");
        }
        if (!WaitAsyncMoveFence(hwnd, FenceTimeoutMs, window.WindowRect, out WindowRescueAttempt? normFenceFail))
            return normFenceFail!;

        WaitForRectConvergence(hwnd, monitors,
            w => MaxRectDeviation(w.WindowRect, targetScreenRect, isFixedSize) <= 4,
            out WindowInspectInfo? after);
        if (after is null)
            return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在归位后已关闭。");

        // Cross-DPI move can trigger WM_DPICHANGED adjustment on first pass; compensate at most once if deviation > 4px.
        if (MaxRectDeviation(after.WindowRect, targetScreenRect, isFixedSize) > 4)
        {
            if (SetWindowPos(hwnd, IntPtr.Zero, targetScreenRect.Left, targetScreenRect.Top,
                targetScreenRect.Width, targetScreenRect.Height, flags))
            {
                if (!WaitAsyncMoveFence(hwnd, FenceTimeoutMs, after.WindowRect, out WindowRescueAttempt? compFenceFail))
                    return compFenceFail!;
                WaitForRectConvergence(hwnd, monitors,
                    w => MaxRectDeviation(w.WindowRect, targetScreenRect, isFixedSize) <= 4,
                    out after);
                if (after is null)
                    return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "窗口在补偿归位后已关闭。");
            }
        }

        int finalDeviation = MaxRectDeviation(after.WindowRect, targetScreenRect, isFixedSize);
        if (finalDeviation > 16)
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.VerificationFailed,
                after.WindowRect,
                0,
                $"已执行归位但回读偏差仍达 {finalDeviation}px（当前 {after.WindowRect.FormatCompact()}，目标 {targetScreenRect.FormatCompact()}）。");
        }

        return new WindowRescueAttempt(
            WindowRescueOutcome.Rescued,
            after.WindowRect,
            0,
            $"已归位至 {after.WindowRect.FormatCompact()}。");
    }

    public bool StartMonitoring(
        Action<nint, string> onWindowActivated,
        Action<nint, bool> onWindowLocationChanged,
        Action<string> onEnvironmentChanged,
        Action onHotkeyPressed)
    {
        if (disposed) return false;
        this.onWindowActivated = onWindowActivated;
        this.onWindowLocationChanged = onWindowLocationChanged;
        this.onEnvironmentChanged = onEnvironmentChanged;
        this.onHotkeyPressed = onHotkeyPressed;

        EnsureMessageSink();
        uint flags = WinEventOutOfContext | WinEventSkipOwnProcess;
        // ONLY install low-frequency system hooks — NEVER install global EVENT_OBJECT_LOCATIONCHANGE (0x800B),
        // which fires hundreds of times/sec across Electron/Chromium/game windows and causes idle CPU & UI-thread stalls.
        if (foregroundHook == IntPtr.Zero)
            foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero, winEventCallback, 0, 0, flags);
        if (minimizeEndHook == IntPtr.Zero)
            minimizeEndHook = SetWinEventHook(EventSystemMinimizeEnd, EventSystemMinimizeEnd, IntPtr.Zero, winEventCallback, 0, 0, flags);
        if (moveSizeEndHook == IntPtr.Zero)
            moveSizeEndHook = SetWinEventHook(EventSystemMoveSizeEnd, EventSystemMoveSizeEnd, IntPtr.Zero, winEventCallback, 0, 0, flags);

        // Cold-start initialization: capture current foreground window bounds immediately so a snap before first switch is not missed.
        if (TryGetForegroundWindowBounds(out nint fg, out WinRect fgRect, out bool fgZoomed, out bool fgIconic) && !fgIconic)
        {
            _ = GetWindowThreadProcessId(fg, out uint fgPid);
            lastForegroundHandle = fg;
            lastForegroundPid = fgPid;
            lastForegroundRect = fgRect;
            lastForegroundZoomed = fgZoomed;
        }

        return foregroundHook != IntPtr.Zero || minimizeEndHook != IntPtr.Zero || moveSizeEndHook != IntPtr.Zero;
    }

    public void StopMonitoring()
    {
        if (foregroundHook != IntPtr.Zero) { UnhookWinEvent(foregroundHook); foregroundHook = IntPtr.Zero; }
        if (minimizeEndHook != IntPtr.Zero) { UnhookWinEvent(minimizeEndHook); minimizeEndHook = IntPtr.Zero; }
        if (moveSizeEndHook != IntPtr.Zero) { UnhookWinEvent(moveSizeEndHook); moveSizeEndHook = IntPtr.Zero; }
        lastForegroundHandle = IntPtr.Zero;
        lastForegroundPid = 0;
        lastForegroundRect = default;
        lastForegroundZoomed = false;
    }

    public HotkeyState ApplyHotkey(WindowHotkey hotkey)
    {
        if (disposed) return new HotkeyState(HotkeyStatus.Disabled, "", "守护已关闭");
        if (hotkey.IsEmpty)
        {
            messageSink?.UnregisterCurrentHotkey();
            return new HotkeyState(HotkeyStatus.Disabled, "", "未设置快捷键");
        }
        EnsureMessageSink();
        return messageSink!.RegisterNewHotkey(hotkey);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopMonitoring();
        messageSink?.Dispose();
        messageSink = null;
        onWindowActivated = null;
        onWindowLocationChanged = null;
        onEnvironmentChanged = null;
        onHotkeyPressed = null;
    }

    private sealed class BoundedPlacementCall
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int CompletedParties;
        public bool Succeeded;
        public int Win32Error;

        public void ReleaseParty()
        {
            if (Interlocked.Increment(ref CompletedParties) == 2)
                Done.Dispose();
        }
    }

    private static bool TrySetWindowPlacementBounded(nint hwnd, WindowPlacement placement, int timeoutMs, out int win32Error, out bool timedOut)
    {
        if (!inFlightPlacementHandles.TryAdd(hwnd, 0))
        {
            win32Error = ErrorTimeout;
            timedOut = true;
            return false;
        }

        if (Interlocked.Increment(ref inFlightPlacementCount) > MaxInFlightPlacements)
        {
            Interlocked.Decrement(ref inFlightPlacementCount);
            inFlightPlacementHandles.TryRemove(hwnd, out _);
            win32Error = ErrorTimeout;
            timedOut = true;
            return false;
        }

        var call = new BoundedPlacementCall();
        WindowPlacement localPlacement = placement;
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                var (targetHwnd, wpCopy, bounded) = ((nint, WindowPlacement, BoundedPlacementCall))state!;
                try
                {
                    bool ok = SetWindowPlacement(targetHwnd, ref wpCopy);
                    bounded.Succeeded = ok;
                    bounded.Win32Error = ok ? 0 : Marshal.GetLastWin32Error();
                }
                catch
                {
                    bounded.Succeeded = false;
                    bounded.Win32Error = ErrorTimeout;
                }
                finally
                {
                    inFlightPlacementHandles.TryRemove(targetHwnd, out _);
                    Interlocked.Decrement(ref inFlightPlacementCount);
                    bounded.Done.Set();
                    bounded.ReleaseParty();
                }
            }, (hwnd, localPlacement, call));
        }
        catch
        {
            inFlightPlacementHandles.TryRemove(hwnd, out _);
            Interlocked.Decrement(ref inFlightPlacementCount);
            call.Done.Dispose();
            win32Error = ErrorTimeout;
            timedOut = true;
            return false;
        }

        bool signaled = call.Done.Wait(timeoutMs);
        if (!signaled)
        {
            call.ReleaseParty();
            win32Error = ErrorTimeout;
            timedOut = true;
            return false;
        }

        bool succeeded = call.Succeeded;
        win32Error = call.Win32Error;
        timedOut = false;
        call.ReleaseParty();
        return succeeded;
    }

    private static bool ProbeWindowResponsive(nint hwnd, uint timeoutMs, WinRect currentRect, out WindowRescueAttempt? failure)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            failure = new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "目标窗口已关闭。");
            return false;
        }
        if (IsHungAppWindow(hwnd))
        {
            failure = BuildHungAttempt(currentRect, "目标窗口当前无响应（Hung），已跳过移动以防本程序界面冻结。");
            return false;
        }
        if (SendMessageTimeoutW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung | SmtoBlock, timeoutMs, out _) == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorInvalidWindowHandle || !IsWindow(hwnd))
            {
                failure = new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, err, "目标窗口已关闭。");
                return false;
            }
            failure = err == ErrorAccessDenied
                ? BuildErrorAttempt(err, currentRect, "探活目标窗口权限受限")
                : BuildHungAttempt(currentRect, $"目标窗口消息循环无响应（超时或阻塞，错误码 {err}），已跳过以防卡死。");
            return false;
        }
        failure = null;
        return true;
    }

    private static bool WaitAsyncMoveFence(nint hwnd, uint timeoutMs, WinRect fallbackRect, out WindowRescueAttempt? failure)
    {
        if (SendMessageTimeoutW(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung | SmtoBlock, timeoutMs, out _) == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ErrorInvalidWindowHandle || !IsWindow(hwnd))
            {
                failure = new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, err, "窗口在移动过程中已关闭。");
                return false;
            }
            failure = err == ErrorAccessDenied
                ? BuildErrorAttempt(err, fallbackRect, "等待窗口移动生效权限受限")
                : BuildHungAttempt(fallbackRect, $"窗口异步移动回读围栏超时（错误码 {err}），已跳过等待以防卡死。");
            return false;
        }
        failure = null;
        return true;
    }

    private static void WaitForRectConvergence(
        nint hwnd,
        IReadOnlyList<MonitorState> monitors,
        Func<WindowInspectInfo, bool> isSettled,
        out WindowInspectInfo? latest)
    {
        latest = InspectWindowCore(hwnd, monitors, fastSkipIneligible: false, pidNameCache: null);
        if (latest is null || isSettled(latest)) return;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Thread.Sleep(12);
            latest = InspectWindowCore(hwnd, monitors, fastSkipIneligible: false, pidNameCache: null);
            if (latest is null || isSettled(latest)) return;
        }
    }

    private static WindowRescueAttempt BuildHungAttempt(WinRect rect, string message) =>
        new(WindowRescueOutcome.HungWindow, rect, ErrorTimeout, message);

    private void EnsureMessageSink()
    {
        if (messageSink is not null) return;
        messageSink = new RescueMessageSink(
            source =>
            {
                if (source is not ("display-power-off" or "power-suspend" or "session-lock"))
                    InvalidateMonitorCache();
                onEnvironmentChanged?.Invoke(source);
            },
            OnWorkAreaSettingChanged,
            () => onHotkeyPressed?.Invoke());
    }

    private void OnWorkAreaSettingChanged()
    {
        var previous = cachedMonitors;
        InvalidateMonitorCache();
        var current = GetMonitors();
        if (previous is not null && SameWorkAreas(previous, current))
            return;
        onEnvironmentChanged?.Invoke("workarea-change");
    }

    private static bool SameWorkAreas(IReadOnlyList<MonitorState> a, IReadOnlyList<MonitorState> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Width != b[i].Width || a[i].Height != b[i].Height
                || a[i].Dpi != b[i].Dpi
                || a[i].WorkX != b[i].WorkX || a[i].WorkY != b[i].WorkY
                || a[i].WorkWidth != b[i].WorkWidth || a[i].WorkHeight != b[i].WorkHeight)
                return false;
        }
        return true;
    }

    private static int MaxRectDeviation(WinRect actual, WinRect target, bool ignoreSize)
    {
        int dev = Math.Max(Math.Abs(actual.Left - target.Left), Math.Abs(actual.Top - target.Top));
        if (!ignoreSize)
            dev = Math.Max(dev, Math.Max(Math.Abs(actual.Width - target.Width), Math.Abs(actual.Height - target.Height)));
        return dev;
    }

    private void OnWinEvent(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime)
    {
        if (disposed || hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;

        if (eventType == EventSystemMoveSizeEnd)
        {
            if (hwnd == lastForegroundHandle && GetWindowRect(hwnd, out NativeRect moved))
            {
                lastForegroundRect = new WinRect(moved.Left, moved.Top, moved.Right, moved.Bottom);
                lastForegroundZoomed = IsZoomed(hwnd);
            }
            onWindowLocationChanged?.Invoke(hwnd, true);
            return;
        }

        if (eventType == EventSystemForeground)
        {
            // Lightweight previous-foreground bounds check catches Win+Arrow snaps / maximize button clicks
            // even across own-process focus round-trips (no prev != hwnd exclusion), with PID check against handle reuse.
            nint prev = lastForegroundHandle;
            if (prev != IntPtr.Zero && IsWindow(prev) && IsWindowVisible(prev) && !IsIconic(prev))
            {
                _ = GetWindowThreadProcessId(prev, out uint prevPid);
                if (prevPid != 0 && prevPid == lastForegroundPid && GetWindowRect(prev, out NativeRect prevNative))
                {
                    var prevRect = new WinRect(prevNative.Left, prevNative.Top, prevNative.Right, prevNative.Bottom);
                    bool prevZoomed = IsZoomed(prev);
                    if (prevRect != lastForegroundRect || prevZoomed != lastForegroundZoomed)
                    {
                        onWindowLocationChanged?.Invoke(prev, false);
                    }
                }
            }

            if (IsWindow(hwnd) && IsWindowVisible(hwnd) && !IsIconic(hwnd) && GetWindowRect(hwnd, out NativeRect curNative))
            {
                _ = GetWindowThreadProcessId(hwnd, out uint curPid);
                lastForegroundHandle = hwnd;
                lastForegroundPid = curPid;
                lastForegroundRect = new WinRect(curNative.Left, curNative.Top, curNative.Right, curNative.Bottom);
                lastForegroundZoomed = IsZoomed(hwnd);
            }
            else
            {
                lastForegroundHandle = IntPtr.Zero;
                lastForegroundPid = 0;
                lastForegroundRect = default;
                lastForegroundZoomed = false;
            }

            onWindowActivated?.Invoke(hwnd, "foreground");
            return;
        }

        if (eventType == EventSystemMinimizeEnd)
        {
            if (GetForegroundWindow() == hwnd && IsWindow(hwnd) && IsWindowVisible(hwnd) && !IsIconic(hwnd)
                && GetWindowRect(hwnd, out NativeRect restNative))
            {
                _ = GetWindowThreadProcessId(hwnd, out uint restPid);
                lastForegroundHandle = hwnd;
                lastForegroundPid = restPid;
                lastForegroundRect = new WinRect(restNative.Left, restNative.Top, restNative.Right, restNative.Bottom);
                lastForegroundZoomed = IsZoomed(hwnd);
            }
            onWindowActivated?.Invoke(hwnd, "restore-from-minimized");
        }
    }

    private static List<MonitorState> QueryMonitorsLightweight()
    {
        var result = new List<MonitorState>(4);
        EnumMonitorProc callback = (nint hMon, nint hdc, ref NativeRect bounds, nint data) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>(), Device = string.Empty };
            if (!GetMonitorInfo(hMon, ref info)) return true;
            int dpi = 96;
            try
            {
                if (GetDpiForMonitor(hMon, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX is >= 48 and <= 960)
                    dpi = (int)dpiX;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            result.Add(new MonitorState(
                info.Device,
                info.Monitor.Left,
                info.Monitor.Top,
                info.Monitor.Right - info.Monitor.Left,
                info.Monitor.Bottom - info.Monitor.Top,
                (info.Flags & 1) != 0,
                dpi)
            {
                WorkX = info.Work.Left,
                WorkY = info.Work.Top,
                WorkWidth = info.Work.Right - info.Work.Left,
                WorkHeight = info.Work.Bottom - info.Work.Top
            });
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return result.OrderBy(m => m.X).ThenBy(m => m.Y).ThenBy(m => m.Device, StringComparer.Ordinal).ToList();
    }

    private static WindowRescueAttempt BuildErrorAttempt(int win32Error, WinRect currentRect, string prefix)
    {
        if (win32Error == ErrorAccessDenied)
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.AccessDeniedUipi,
                currentRect,
                win32Error,
                "目标窗口以管理员权限运行（UIPI 提权受限），当前普通权限无法移动。请手动切换或以相同权限处理。");
        }
        return new WindowRescueAttempt(
            WindowRescueOutcome.Failed,
            currentRect,
            win32Error,
            $"{prefix}（Win32 错误码 {win32Error}）。");
    }

    private static WindowInspectInfo? InspectWindowCore(
        nint hwnd,
        IReadOnlyList<MonitorState> monitors,
        bool fastSkipIneligible,
        Dictionary<uint, string>? pidNameCache)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;

        bool isVisible = IsWindowVisible(hwnd);
        bool isIconic = IsIconic(hwnd);
        if (fastSkipIneligible && (!isVisible || isIconic)) return null;

        nint style = GetWindowLongPtrCompat(hwnd, GwlStyle);
        nint exStyle = GetWindowLongPtrCompat(hwnd, GwlExStyle);
        bool isChild = ((long)style & WindowRescueEvaluator.WsChild) != 0;
        if (fastSkipIneligible
            && (isChild
                || ((long)exStyle & WindowRescueEvaluator.WsExToolWindow) != 0
                || ((long)exStyle & WindowRescueEvaluator.WsExNoActivate) != 0))
            return null;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        bool isOwnProcess = pid == (uint)Environment.ProcessId;
        if (fastSkipIneligible && isOwnProcess) return null;

        bool isZoomed = IsZoomed(hwnd);
        bool hasOwner = GetWindow(hwnd, GwOwner) != IntPtr.Zero;

        if (!GetWindowRect(hwnd, out NativeRect wr)) return null;
        var windowRect = new WinRect(wr.Left, wr.Top, wr.Right, wr.Bottom);
        if (fastSkipIneligible && windowRect.IsEmpty) return null;

        int showCmd = WindowRescueEvaluator.SwShowNormal;
        bool restoreToMaximized = false;
        WinRect normalRect = windowRect;
        var wp = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (GetWindowPlacement(hwnd, ref wp))
        {
            showCmd = wp.ShowCmd;
            restoreToMaximized = (wp.Flags & WpfRestoreToMaximized) != 0;
            var rawNormal = new WinRect(wp.NormalPosition.Left, wp.NormalPosition.Top, wp.NormalPosition.Right, wp.NormalPosition.Bottom);
            bool isToolWindow = ((long)exStyle & WindowRescueEvaluator.WsExToolWindow) != 0;
            bool isDeadlockRaw = rawNormal.Left <= -10000 || rawNormal.Top <= -10000;
            normalRect = isToolWindow || isDeadlockRaw || monitors.Count == 0
                ? rawNormal
                : WindowRescueEvaluator.FromWorkspaceRect(rawNormal, monitors);
        }

        bool isCloaked = false;
        WinRect extendedFrame = windowRect;
        try
        {
            if (DwmGetWindowAttributeInt(hwnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0)
                isCloaked = cloaked != 0;
            if (fastSkipIneligible && isCloaked) return null;
            if (DwmGetWindowAttributeRect(hwnd, DwmwaExtendedFrameBounds, out NativeRect ef, Marshal.SizeOf<NativeRect>()) == 0)
                extendedFrame = new WinRect(ef.Left, ef.Top, ef.Right, ef.Bottom);
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }

        string className = ReadClassName(hwnd);
        if (fastSkipIneligible && WindowRescueEvaluator.IsBuiltInProtectedClass(className)) return null;

        string processName = ReadProcessNameCached(pid, pidNameCache);
        if (fastSkipIneligible && WindowRescueEvaluator.IsBuiltInProtectedProcess(processName)) return null;

        string title = ReadWindowText(hwnd);

        return new WindowInspectInfo(
            Handle: hwnd,
            ProcessId: unchecked((int)pid),
            ProcessName: processName,
            ClassName: className,
            Title: title,
            WindowRect: windowRect,
            NormalRect: normalRect,
            ExtendedFrameRect: extendedFrame,
            Style: style,
            ExStyle: exStyle,
            ShowCmd: showCmd,
            IsVisible: isVisible,
            IsIconic: isIconic,
            IsZoomed: isZoomed,
            IsCloaked: isCloaked,
            HasOwner: hasOwner,
            IsChild: isChild,
            IsOwnProcess: isOwnProcess,
            RestoreToMaximized: restoreToMaximized);
    }

    private static string ReadClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : "";
    }

    private static string ReadWindowText(nint hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        int cap = Math.Min(len + 1, 512);
        var sb = new StringBuilder(cap);
        int actual = GetWindowText(hwnd, sb, cap);
        return actual > 0 ? sb.ToString(0, actual) : "";
    }

    private static string ReadProcessNameCached(uint pid, Dictionary<uint, string>? cache)
    {
        if (pid == 0) return "";
        if (cache is not null && cache.TryGetValue(pid, out string? cached))
            return cached;
        string name = ReadProcessName(pid);
        if (cache is not null) cache[pid] = name;
        return name;
    }

    private static string ReadProcessName(uint pid)
    {
        if (pid == 0) return "";
        nint process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return "";
        try
        {
            int size = 512;
            var sb = new StringBuilder(size);
            if (!QueryFullProcessImageName(process, 0, sb, ref size) || size <= 0) return "";
            string fullPath = sb.ToString(0, size);
            return Path.GetFileNameWithoutExtension(fullPath);
        }
        catch { return ""; }
        finally { CloseHandle(process); }
    }

    private static nint GetWindowLongPtrCompat(nint hwnd, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hwnd, index) : new nint(GetWindowLong32(hwnd, index));

    /// <summary>
    /// Hidden top-level NativeWindow receiving display, DPI, workarea, power, WTS session and WM_HOTKEY broadcasts.
    /// Zero-blocking WndProc: copies value payloads synchronously and dispatches asynchronously via PostMessageW(WM_APP+1)
    /// so Windows broadcast senders never stall waiting on our UI thread.
    /// </summary>
    internal sealed class RescueMessageSink : NativeWindow, IDisposable
    {
        private const int HotkeyId = 0x5652; // "VR"
        private const int MaxPendingActions = 256;
        private const int WmDestroy = 0x0002;
        private const int WmSettingChange = 0x001A;
        private const int SpiSetWorkArea = 0x002F;
        private const int WmDisplayChange = 0x007E;
        private const int WmDpiChanged = 0x02E0;
        private const int WmPowerBroadcast = 0x0218;
        private const int WmWtsSessionChange = 0x02B1;
        private const int WmHotkey = 0x0312;
        private const uint WmAppDispatch = 0x8001;

        private const int PbtApmSuspend = 0x0004;
        private const int PbtApmResumeSuspend = 0x0007;
        private const int PbtApmResumeAutomatic = 0x0012;
        private const int PbtPowerSettingChange = 0x8013;

        private const int WtsConsoleConnect = 0x1;
        private const int WtsConsoleDisconnect = 0x2;
        private const int WtsRemoteConnect = 0x3;
        private const int WtsRemoteDisconnect = 0x4;
        private const int WtsSessionLock = 0x7;
        private const int WtsSessionUnlock = 0x8;
        private const int NotifyForThisSession = 0;
        private const uint DeviceNotifyWindowHandle = 0;

        private readonly Action<string> onEnvironmentChanged;
        private readonly Action onWorkAreaSettingChanged;
        private readonly Action onHotkeyPressed;
        private readonly PowerDisplayStateTracker powerTracker = new();
        private readonly ConcurrentQueue<Action> pendingActions = new();
        private int pendingActionCount;
        private int dispatchScheduled;
        private nint consoleDisplayNotify;
        private nint monitorPowerNotify;
        private bool wtsRegistered;
        private bool hotkeyRegistered;
        private bool disposed;

        public RescueMessageSink(Action<string> onEnvironmentChanged, Action onWorkAreaSettingChanged, Action onHotkeyPressed)
        {
            this.onEnvironmentChanged = onEnvironmentChanged;
            this.onWorkAreaSettingChanged = onWorkAreaSettingChanged;
            this.onHotkeyPressed = onHotkeyPressed;

            var cp = new CreateParams
            {
                Caption = "DesktopLayoutVault.WindowRescueSink",
                Style = unchecked((int)0x80000000), // WS_POPUP (hidden)
                ExStyle = 0x08000080, // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                X = 0,
                Y = 0,
                Width = 0,
                Height = 0
            };
            CreateHandle(cp);

            if (Handle != IntPtr.Zero)
            {
                try
                {
                    Guid g1 = PowerDisplayStateTracker.GuidConsoleDisplayState;
                    consoleDisplayNotify = RegisterPowerSettingNotification(Handle, ref g1, DeviceNotifyWindowHandle);
                    Guid g2 = PowerDisplayStateTracker.GuidMonitorPowerOn;
                    monitorPowerNotify = RegisterPowerSettingNotification(Handle, ref g2, DeviceNotifyWindowHandle);
                }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }

                try
                {
                    wtsRegistered = WTSRegisterSessionNotification(Handle, NotifyForThisSession);
                }
                catch (EntryPointNotFoundException) { }
                catch (DllNotFoundException) { }
            }
        }

        public HotkeyState RegisterNewHotkey(WindowHotkey hotkey)
        {
            UnregisterCurrentHotkey();
            if (hotkey.IsEmpty)
                return new HotkeyState(HotkeyStatus.Disabled, "", "未设置快捷键");
            if (Handle == IntPtr.Zero)
                return new HotkeyState(HotkeyStatus.Error, hotkey.Normalized, "快捷键监听窗口未就绪");

            if (RegisterHotKey(Handle, HotkeyId, hotkey.RegistrationModifiers, hotkey.VirtualKey))
            {
                hotkeyRegistered = true;
                return new HotkeyState(HotkeyStatus.Registered, hotkey.Normalized, $"已启用 {hotkey.Normalized}");
            }

            int err = Marshal.GetLastWin32Error();
            if (err == ErrorHotkeyAlreadyRegistered)
                return new HotkeyState(HotkeyStatus.Conflict, hotkey.Normalized, $"快捷键 {hotkey.Normalized} 被其他程序占用");
            return new HotkeyState(HotkeyStatus.Error, hotkey.Normalized, $"快捷键注册失败（错误码 {err}）");
        }

        public void UnregisterCurrentHotkey()
        {
            if (hotkeyRegistered && Handle != IntPtr.Zero)
            {
                try { UnregisterHotKey(Handle, HotkeyId); } catch { }
            }
            hotkeyRegistered = false;
        }

        internal void EnqueueDispatch(Action work)
        {
            if (disposed || Handle == IntPtr.Zero) return;
            if (Interlocked.Increment(ref pendingActionCount) > MaxPendingActions)
            {
                Interlocked.Decrement(ref pendingActionCount);
                return;
            }
            pendingActions.Enqueue(work);
            if (Interlocked.Exchange(ref dispatchScheduled, 1) == 0)
            {
                if (!PostMessageW(Handle, WmAppDispatch, IntPtr.Zero, IntPtr.Zero))
                    Interlocked.Exchange(ref dispatchScheduled, 0);
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDestroy)
            {
                while (pendingActions.TryDequeue(out _)) { }
                Interlocked.Exchange(ref pendingActionCount, 0);
                Interlocked.Exchange(ref dispatchScheduled, 0);
                UnregisterNotificationsAndHotkey();
                base.WndProc(ref m);
                return;
            }

            if ((uint)m.Msg == WmAppDispatch)
            {
                Interlocked.Exchange(ref dispatchScheduled, 0);
                while (!disposed && pendingActions.TryDequeue(out Action? work))
                {
                    Interlocked.Decrement(ref pendingActionCount);
                    try { work(); }
                    catch { /* Isolate per-event handler exceptions to protect the message loop. */ }
                }
                if (!disposed && !pendingActions.IsEmpty && Handle != IntPtr.Zero
                    && Interlocked.Exchange(ref dispatchScheduled, 1) == 0)
                {
                    if (!PostMessageW(Handle, WmAppDispatch, IntPtr.Zero, IntPtr.Zero))
                        Interlocked.Exchange(ref dispatchScheduled, 0);
                }
                return;
            }

            if (!disposed)
            {
                switch (m.Msg)
                {
                    case WmSettingChange:
                        if (unchecked((int)m.WParam.ToInt64()) == SpiSetWorkArea)
                            EnqueueDispatch(onWorkAreaSettingChanged);
                        break;
                    case WmDisplayChange:
                        EnqueueDispatch(() => onEnvironmentChanged("display-change"));
                        break;
                    case WmDpiChanged:
                        EnqueueDispatch(() => onEnvironmentChanged("dpi-changed"));
                        break;
                    case WmPowerBroadcast:
                        int wParam = unchecked((int)m.WParam.ToInt64());
                        if (wParam == PbtApmSuspend)
                        {
                            EnqueueDispatch(() => onEnvironmentChanged("power-suspend"));
                        }
                        else if (wParam is PbtApmResumeAutomatic or PbtApmResumeSuspend)
                        {
                            EnqueueDispatch(() => onEnvironmentChanged("power-resume"));
                        }
                        else if (wParam == PbtPowerSettingChange && m.LParam != IntPtr.Zero)
                        {
                            // CRITICAL: copy PowerSetting GUID and int state synchronously before WndProc returns;
                            // NEVER dereference m.LParam asynchronously after WndProc exits!
                            var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(m.LParam);
                            if (setting.DataLength >= 4)
                            {
                                Guid powerGuid = setting.PowerSetting;
                                int state = Marshal.ReadInt32(m.LParam + Marshal.OffsetOf<PowerBroadcastSetting>(nameof(PowerBroadcastSetting.Data)).ToInt32());
                                EnqueueDispatch(() =>
                                {
                                    DisplayPowerTransition transition = powerTracker.EvaluateTransition(powerGuid, state);
                                    if (transition == DisplayPowerTransition.TurnedOff)
                                        onEnvironmentChanged("display-power-off");
                                    else if (transition == DisplayPowerTransition.WokeUp)
                                        onEnvironmentChanged("display-power-on");
                                });
                            }
                        }
                        break;
                    case WmWtsSessionChange:
                        int sessionEvent = unchecked((int)m.WParam.ToInt64());
                        if (sessionEvent is WtsSessionLock or WtsConsoleDisconnect or WtsRemoteDisconnect)
                            EnqueueDispatch(() => onEnvironmentChanged("session-lock"));
                        else if (sessionEvent is WtsSessionUnlock or WtsRemoteConnect or WtsConsoleConnect)
                            EnqueueDispatch(() => onEnvironmentChanged("session-change"));
                        break;
                    case WmHotkey:
                        if (m.WParam.ToInt64() == HotkeyId)
                            EnqueueDispatch(onHotkeyPressed);
                        break;
                }
            }
            base.WndProc(ref m);
        }

        private void UnregisterNotificationsAndHotkey()
        {
            UnregisterCurrentHotkey();
            if (consoleDisplayNotify != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(consoleDisplayNotify); } catch { }
                consoleDisplayNotify = IntPtr.Zero;
            }
            if (monitorPowerNotify != IntPtr.Zero)
            {
                try { UnregisterPowerSettingNotification(monitorPowerNotify); } catch { }
                monitorPowerNotify = IntPtr.Zero;
            }
            if (wtsRegistered && Handle != IntPtr.Zero)
            {
                try { WTSUnRegisterSessionNotification(Handle); } catch { }
                wtsRegistered = false;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            while (pendingActions.TryDequeue(out _)) { }
            Interlocked.Exchange(ref pendingActionCount, 0);
            Interlocked.Exchange(ref dispatchScheduled, 0);
            UnregisterNotificationsAndHotkey();
            if (Handle != IntPtr.Zero) DestroyHandle();
        }
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    private delegate bool EnumMonitorProc(nint monitor, nint hdc, ref NativeRect bounds, nint data);
    private delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint hdc, nint clip, EnumMonitorProc callback, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(nint hwnd, [In] ref WindowPlacement placement);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll", EntryPoint = "PostMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32(nint hwnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hwnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint hwnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint hwnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint RegisterPowerSettingNotification(nint hRecipient, ref Guid powerSettingGuid, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(nint handle);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint hwnd, int flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint hwnd);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(nint hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(nint hwnd, int attribute, out NativeRect rect, int size);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(nint process, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

/// <summary>In-memory fake window system for offline self-tests and isolated UI rendering previews.</summary>
internal sealed class FakeWindowSystem : IWindowSystem
{
    public sealed record RescueCall(
        nint Handle,
        WinRect TargetScreenRect,
        WinRect PlacementWorkspaceRect,
        int PlacementShowCmd,
        bool Activate);

    public sealed record RestoreCall(
        nint Handle,
        WinRect TargetScreenRect,
        WinRect PlacementWorkspaceRect,
        bool TargetMaximized,
        bool PreserveMinimized,
        bool FixedSizeNoSizeFlag,
        int PlacementShowCmd,
        bool Activate,
        int SetWindowPosCount,
        bool UnmaximizedBeforeCrossMonitorMove = false);

    public List<MonitorState> Monitors { get; set; } = new();
    public Dictionary<nint, WindowInspectInfo> Windows { get; } = new();
    public HashSet<nint> AccessDeniedHandles { get; } = new();
    public HashSet<nint> StuckHandles { get; } = new();
    public HashSet<nint> StuckRestoreHandles { get; } = new();
    public HashSet<nint> CrossMonitorMaxBlockedHandles { get; } = new();
    public HashSet<nint> HungHandles { get; } = new();
    public HashSet<nint> FirstMoveOffsetHandles { get; } = new();
    public HashSet<string> ConflictingHotkeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FullscreenGameForeground { get; set; }
    public bool AnotherAppHasFocus { get; set; } = true;
    public nint ForegroundHandle { get; set; }
    public bool MonitoringActive { get; private set; }
    public WindowHotkey RegisteredHotkey { get; private set; } = WindowHotkey.Empty;
    public List<RescueCall> RescueCalls { get; } = new();
    public List<RestoreCall> RestoreCalls { get; } = new();
    public int EnumerateCallCount { get; private set; }
    public int InspectCallCount { get; private set; }
    public int ForegroundProbeCallCount { get; private set; }

    private Action<nint, string>? onWindowActivated;
    private Action<nint, bool>? onWindowLocationChanged;
    private Action<string>? onEnvironmentChanged;
    private Action? onHotkeyPressed;

    public void ResetCounters()
    {
        EnumerateCallCount = 0;
        InspectCallCount = 0;
        ForegroundProbeCallCount = 0;
    }

    public IReadOnlyList<MonitorState> GetMonitors() => Monitors.ToList();

    public IReadOnlyList<WindowInspectInfo> EnumerateTopLevelWindows()
    {
        EnumerateCallCount++;
        return Windows.Values.ToList();
    }

    public WindowInspectInfo? InspectWindow(nint handle, IReadOnlyList<MonitorState>? monitors = null, bool fastSkipIneligible = false)
    {
        InspectCallCount++;
        return Windows.TryGetValue(handle, out var info) ? info : null;
    }

    public bool IsWindowAlive(nint handle) => Windows.ContainsKey(handle);

    public bool IsForegroundFullscreenGame(IReadOnlyList<MonitorState> monitors) => FullscreenGameForeground;

    public bool TryGetForegroundWindowBounds(out nint handle, out WinRect windowRect, out bool isZoomed, out bool isIconic)
    {
        ForegroundProbeCallCount++;
        if (ForegroundHandle != IntPtr.Zero && Windows.TryGetValue(ForegroundHandle, out WindowInspectInfo? info)
            && info.IsVisible && !info.IsOwnProcess)
        {
            handle = info.Handle;
            windowRect = info.WindowRect;
            isZoomed = info.IsZoomed;
            isIconic = info.IsIconic;
            return true;
        }
        handle = IntPtr.Zero;
        windowRect = default;
        isZoomed = false;
        isIconic = false;
        return false;
    }

    public WindowRescueAttempt RescueWindow(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool activate,
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings settings)
    {
        if (!Windows.TryGetValue(window.Handle, out var live))
            return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "目标窗口已关闭。");

        if (HungHandles.Contains(window.Handle))
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.HungWindow,
                live.WindowRect,
                0,
                "目标窗口当前无响应（Hung），已跳过移动以防止界面冻结。");
        }

        int showCmd = activate ? WindowRescueEvaluator.SwShowNormal : WindowRescueEvaluator.SwShowNoActivate;
        WinRect workspaceTarget = WindowRescueEvaluator.ToWorkspaceRect(targetScreenRect, monitors);
        RescueCalls.Add(new RescueCall(window.Handle, targetScreenRect, workspaceTarget, showCmd, activate));

        if (AccessDeniedHandles.Contains(window.Handle))
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.AccessDeniedUipi,
                live.WindowRect,
                5,
                "目标窗口以管理员权限运行（UIPI 提权受限），当前普通权限无法移动。");
        }

        if (StuckHandles.Contains(window.Handle))
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.VerificationFailed,
                live.WindowRect,
                0,
                "已执行拉回但回读仍处于异常。");
        }

        WinRect normalScreen = WindowRescueEvaluator.FromWorkspaceRect(workspaceTarget, monitors);
        WindowInspectInfo updated = live with
        {
            WindowRect = targetScreenRect,
            NormalRect = normalScreen,
            ExtendedFrameRect = targetScreenRect,
            ShowCmd = showCmd,
            IsIconic = false,
            IsZoomed = false
        };
        Windows[window.Handle] = updated;

        WindowAnomalyKind remaining = WindowRescueEvaluator.EvaluateAnomaly(updated, settings, monitors, out string reason);
        if (remaining != WindowAnomalyKind.None)
            return new WindowRescueAttempt(WindowRescueOutcome.VerificationFailed, updated.WindowRect, 0, reason);

        return new WindowRescueAttempt(WindowRescueOutcome.Rescued, updated.WindowRect, 0, $"已安全召回至 {updated.WindowRect.FormatCompact()}。");
    }

    public WindowRescueAttempt RestoreWindowPlacement(
        WindowInspectInfo window,
        WinRect targetScreenRect,
        bool targetMaximized,
        bool preserveMinimized,
        bool activate,
        IReadOnlyList<MonitorState> monitors)
    {
        if (!Windows.TryGetValue(window.Handle, out var live))
            return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "目标窗口已关闭。");

        if (HungHandles.Contains(window.Handle))
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.HungWindow,
                live.WindowRect,
                0,
                "目标窗口当前无响应（Hung），已跳过归位以防界面冻结。");
        }

        bool isFixedSize = ((long)live.Style & WindowRescueEvaluator.WsThickFrame) == 0;
        WinRect workspaceTarget = WindowRescueEvaluator.ToWorkspaceRect(targetScreenRect, monitors);
        int showCmd = preserveMinimized
            ? WindowRescueEvaluator.SwShowMinNoActive
            : targetMaximized
                ? (activate || !AnotherAppHasFocus ? WindowRescueEvaluator.SwShowMaximized : WindowRescueEvaluator.SwShowNoActivate)
                : activate ? WindowRescueEvaluator.SwShowNormal : WindowRescueEvaluator.SwShowNoActivate;

        if (AccessDeniedHandles.Contains(window.Handle))
        {
            RestoreCalls.Add(new RestoreCall(window.Handle, targetScreenRect, workspaceTarget, targetMaximized, preserveMinimized, isFixedSize, showCmd, activate, 0));
            return new WindowRescueAttempt(
                WindowRescueOutcome.AccessDeniedUipi,
                preserveMinimized ? live.NormalRect : live.WindowRect,
                5,
                "目标窗口以管理员权限运行（UIPI 提权受限），当前普通权限无法移动。");
        }

        WinRect normalScreen = WindowRescueEvaluator.FromWorkspaceRect(workspaceTarget, monitors);

        if (preserveMinimized)
        {
            RestoreCalls.Add(new RestoreCall(window.Handle, targetScreenRect, workspaceTarget, targetMaximized, true, isFixedSize, showCmd, activate, 0));
            Windows[window.Handle] = live with
            {
                NormalRect = normalScreen,
                ShowCmd = WindowRescueEvaluator.SwShowMinNoActive,
                IsIconic = true,
                RestoreToMaximized = targetMaximized
            };
            return new WindowRescueAttempt(WindowRescueOutcome.Rescued, normalScreen, 0, $"已静默修正最小化窗口还原位置至 {normalScreen.FormatCompact()}（保持最小化不抢焦点）。");
        }

        if (targetMaximized)
        {
            MonitorState targetMon = WindowRescueEvaluator.FindPlacementMonitor(targetScreenRect, monitors);
            MonitorState currentMon = WindowRescueEvaluator.FindPlacementMonitor(live.WindowRect, monitors);
            WinRect work = WinRect.FromRectangle(targetMon.GetEffectiveWorkArea());
            bool unmaxCross = live.IsZoomed && !WindowPositionEvaluator.SameMonitorGeometry(currentMon, targetMon);

            RestoreCalls.Add(new RestoreCall(window.Handle, targetScreenRect, workspaceTarget, true, false, isFixedSize, showCmd, activate, unmaxCross || !activate ? 1 : 0, unmaxCross));
            if (CrossMonitorMaxBlockedHandles.Contains(window.Handle))
            {
                return new WindowRescueAttempt(WindowRescueOutcome.VerificationFailed, live.WindowRect, 0, "回读校验未通过：窗口未在目标显示器保持最大化状态。");
            }

            if (!activate && AnotherAppHasFocus)
            {
                Windows[window.Handle] = live with
                {
                    WindowRect = work,
                    NormalRect = normalScreen,
                    ExtendedFrameRect = work,
                    ShowCmd = WindowRescueEvaluator.SwShowNoActivate,
                    IsIconic = false,
                    IsZoomed = false
                };
                return new WindowRescueAttempt(WindowRescueOutcome.Rescued, work, 0, $"已静默移回目标屏幕工作区（{work.FormatCompact()}，防抢焦点未切换前台）。");
            }

            WinRect maxRect = new(work.Left - 8, work.Top - 8, work.Right + 8, work.Bottom + 8);
            Windows[window.Handle] = live with
            {
                WindowRect = maxRect,
                NormalRect = normalScreen,
                ExtendedFrameRect = work,
                ShowCmd = WindowRescueEvaluator.SwShowMaximized,
                IsIconic = false,
                IsZoomed = true
            };
            return new WindowRescueAttempt(WindowRescueOutcome.Rescued, maxRect, 0, $"已恢复至目标屏幕并最大化（{maxRect.FormatCompact()}）。");
        }

        int swpCount = FirstMoveOffsetHandles.Remove(window.Handle) ? 2 : 1;
        RestoreCalls.Add(new RestoreCall(window.Handle, targetScreenRect, workspaceTarget, false, false, isFixedSize, showCmd, activate, swpCount));
        if (StuckRestoreHandles.Contains(window.Handle))
        {
            return new WindowRescueAttempt(
                WindowRescueOutcome.VerificationFailed,
                live.WindowRect,
                0,
                $"已执行归位但回读偏差仍超阈值（当前 {live.WindowRect.FormatCompact()}，目标 {targetScreenRect.FormatCompact()}）。");
        }

        WinRect appliedRect = isFixedSize
            ? new WinRect(targetScreenRect.Left, targetScreenRect.Top, targetScreenRect.Left + live.WindowRect.Width, targetScreenRect.Top + live.WindowRect.Height)
            : targetScreenRect;

        Windows[window.Handle] = live with
        {
            WindowRect = appliedRect,
            NormalRect = appliedRect,
            ExtendedFrameRect = appliedRect,
            ShowCmd = showCmd,
            IsIconic = false,
            IsZoomed = false
        };
        return new WindowRescueAttempt(WindowRescueOutcome.Rescued, appliedRect, 0, $"已归位至 {appliedRect.FormatCompact()}。");
    }

    public bool StartMonitoring(
        Action<nint, string> onWindowActivated,
        Action<nint, bool> onWindowLocationChanged,
        Action<string> onEnvironmentChanged,
        Action onHotkeyPressed)
    {
        this.onWindowActivated = onWindowActivated;
        this.onWindowLocationChanged = onWindowLocationChanged;
        this.onEnvironmentChanged = onEnvironmentChanged;
        this.onHotkeyPressed = onHotkeyPressed;
        MonitoringActive = true;
        return true;
    }

    public void StopMonitoring() => MonitoringActive = false;

    public HotkeyState ApplyHotkey(WindowHotkey hotkey)
    {
        if (hotkey.IsEmpty)
        {
            RegisteredHotkey = WindowHotkey.Empty;
            return new HotkeyState(HotkeyStatus.Disabled, "", "未设置快捷键");
        }
        if (ConflictingHotkeys.Contains(hotkey.Normalized))
        {
            RegisteredHotkey = WindowHotkey.Empty;
            return new HotkeyState(HotkeyStatus.Conflict, hotkey.Normalized, $"快捷键 {hotkey.Normalized} 被其他程序占用");
        }
        RegisteredHotkey = hotkey;
        return new HotkeyState(HotkeyStatus.Registered, hotkey.Normalized, $"已启用 {hotkey.Normalized}");
    }

    public void SimulateWindowActivated(nint handle, string source = "foreground") => onWindowActivated?.Invoke(handle, source);
    public void SimulateLocationChanged(nint handle) => onWindowLocationChanged?.Invoke(handle, false);
    public void SimulateMoveSizeEnd(nint handle) => onWindowLocationChanged?.Invoke(handle, true);
    public void SimulateEnvironmentChanged(string source = "display-change") => onEnvironmentChanged?.Invoke(source);
    public void SimulateHotkeyPressed() => onHotkeyPressed?.Invoke();

    public void Dispose() => StopMonitoring();
}
