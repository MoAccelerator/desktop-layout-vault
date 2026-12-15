using System.Globalization;
using System.Text.Json.Serialization;

namespace DesktopLayoutVault;

/// <summary>Persisted under StoreSettings.WindowPositionGuard; missing in <= v1.4.0 settings.json defaults cleanly.</summary>
public sealed class WindowPositionGuardSettings
{
    public const int MinDriftThresholdPx = 4;
    public const int MaxDriftThresholdPx = 200;
    public const int DefaultDriftThresholdPx = 8;

    public bool Enabled { get; set; } = true;
    public bool AutoRestoreOnWakeOrDisplayChange { get; set; } = true;
    public bool AutoTrackUserMoves { get; set; } = true;
    public bool LockBaseline { get; set; } = false;
    public bool RestoreSizeAndMaximized { get; set; } = true;
    public bool RestoreMinimizedNormalRect { get; set; } = true;
    public int DriftThresholdPx { get; set; } = DefaultDriftThresholdPx;

    public WindowPositionGuardSettings Clone() => new()
    {
        Enabled = Enabled,
        AutoRestoreOnWakeOrDisplayChange = AutoRestoreOnWakeOrDisplayChange,
        AutoTrackUserMoves = AutoTrackUserMoves,
        LockBaseline = LockBaseline,
        RestoreSizeAndMaximized = RestoreSizeAndMaximized,
        RestoreMinimizedNormalRect = RestoreMinimizedNormalRect,
        DriftThresholdPx = DriftThresholdPx
    };
}

public sealed class WindowPositionEntry
{
    public long LastHandle { get; set; }
    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Title { get; set; } = "";
    public WinRect WindowRect { get; set; }
    public WinRect NormalRect { get; set; }
    public bool IsMaximized { get; set; }
    public bool IsMinimized { get; set; }
    public bool IsFixedSize { get; set; }
    public string MonitorDevice { get; set; } = "";
    public DateTimeOffset CapturedAt { get; set; }

    [JsonIgnore] public nint Handle => unchecked((nint)LastHandle);

    public WindowPositionEntry Clone() => new()
    {
        LastHandle = LastHandle,
        ProcessId = ProcessId,
        ProcessName = ProcessName,
        ClassName = ClassName,
        Title = Title,
        WindowRect = WindowRect,
        NormalRect = NormalRect,
        IsMaximized = IsMaximized,
        IsMinimized = IsMinimized,
        IsFixedSize = IsFixedSize,
        MonitorDevice = MonitorDevice,
        CapturedAt = CapturedAt
    };

    public static WindowPositionEntry FromWindow(WindowInspectInfo window, IReadOnlyList<MonitorState> monitors, DateTimeOffset capturedAt)
    {
        bool minimized = window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized;
        bool maximized = window.IsZoomed || window.ShowCmd == WindowRescueEvaluator.SwShowMaximized || (minimized && window.RestoreToMaximized);
        bool fixedSize = ((long)window.Style & WindowRescueEvaluator.WsThickFrame) == 0;

        WinRect refRect;
        string device = "";
        if (!minimized && maximized && monitors.Count > 0)
        {
            // For maximized windows (including cross-monitor Aero Snap), WindowRect governs the true monitor even when
            // Win32 rcNormalPosition still sits on the previous monitor.
            MonitorState activeMon = WindowRescueEvaluator.FindPlacementMonitor(window.WindowRect, monitors);
            device = activeMon.Device;
            WinRect candidateNormal = window.NormalRect.IsEmpty ? window.WindowRect : window.NormalRect;
            refRect = WindowPositionEvaluator.SameMonitorGeometry(WindowRescueEvaluator.FindPlacementMonitor(candidateNormal, monitors), activeMon)
                ? candidateNormal
                : WindowPositionEvaluator.ClampRectToMonitor(candidateNormal, activeMon);
        }
        else
        {
            refRect = minimized || window.IsZoomed ? window.NormalRect : window.WindowRect;
            if (refRect.IsEmpty) refRect = window.WindowRect;
            device = monitors.Count > 0 ? WindowRescueEvaluator.FindPlacementMonitor(refRect, monitors).Device : "";
        }

        return new WindowPositionEntry
        {
            LastHandle = window.Handle.ToInt64(),
            ProcessId = window.ProcessId,
            ProcessName = WindowRescueSettings.NormalizeProcessName(window.ProcessName),
            ClassName = window.ClassName?.Trim() ?? "",
            Title = window.Title ?? "",
            WindowRect = window.WindowRect,
            NormalRect = refRect,
            IsMaximized = maximized,
            IsMinimized = minimized,
            IsFixedSize = fixedSize,
            MonitorDevice = device,
            CapturedAt = capturedAt
        };
    }
}

public sealed class TopologyBaseline
{
    public string TopologyKey { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public List<MonitorState> Monitors { get; set; } = new();
    public List<WindowPositionEntry> Windows { get; set; } = new();
}

public sealed class WindowPositionPreset
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TopologyKey { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<MonitorState> Monitors { get; set; } = new();
    public List<WindowPositionEntry> Windows { get; set; } = new();
}

public sealed class WindowPositionsDocument
{
    public const int CurrentFormatVersion = 1;
    public const int MaxTopologies = 16;
    public const int MaxWindowsPerTopology = 200;
    public const int MaxPresets = 50;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public Dictionary<string, TopologyBaseline> TopologyBaselines { get; set; } = new(StringComparer.Ordinal);
    public List<WindowPositionPreset> Presets { get; set; } = new();
}

public enum WindowDriftStatus
{
    Untracked = 0,
    Aligned = 1,
    Drifted = 2,
    Excluded = 3,
    Layer1Anomaly = 4
}

public sealed record WindowDriftEvaluation(
    WindowInspectInfo Window,
    WindowPositionEntry? Baseline,
    WindowDriftStatus Status,
    int DeltaX,
    int DeltaY,
    int DeltaWidth,
    int DeltaHeight,
    bool MaximizedMismatch,
    WinRect? TargetRect,
    bool TargetMaximized,
    bool PreserveMinimized,
    string Reason)
{
    public string FormatDelta()
    {
        if (Status == WindowDriftStatus.Untracked) return "未记录";
        if (Status == WindowDriftStatus.Excluded) return "已排除";
        if (Status == WindowDriftStatus.Layer1Anomaly) return "待异常恢复";
        if (Status == WindowDriftStatus.Aligned) return "已对齐";

        var parts = new List<string>(5);
        if (DeltaX != 0) parts.Add(FormattableString.Invariant($"ΔX {(DeltaX > 0 ? "+" : "")}{DeltaX}"));
        if (DeltaY != 0) parts.Add(FormattableString.Invariant($"ΔY {(DeltaY > 0 ? "+" : "")}{DeltaY}"));
        if (DeltaWidth != 0) parts.Add(FormattableString.Invariant($"ΔW {(DeltaWidth > 0 ? "+" : "")}{DeltaWidth}"));
        if (DeltaHeight != 0) parts.Add(FormattableString.Invariant($"ΔH {(DeltaHeight > 0 ? "+" : "")}{DeltaHeight}"));
        if (MaximizedMismatch) parts.Add(TargetMaximized ? "需最大化" : "需还原");
        if (PreserveMinimized) parts.Add("最小化还原位");
        return parts.Count > 0 ? string.Join(" · ", parts) : "位置偏移";
    }
}

public sealed record WindowUndoItem(
    nint Handle,
    int ProcessId,
    string ProcessName,
    string ClassName,
    string Title,
    WinRect BeforeRect,
    bool BeforeMaximized,
    bool BeforeMinimized,
    bool BeforeFixedSize,
    WinRect BeforeWindowRect = default,
    bool BeforeRestoreToMaximized = false);

public sealed record WindowUndoBatch(
    DateTimeOffset Timestamp,
    string SourceName,
    List<WindowUndoItem> Items);

public sealed record WindowPositionBatchSummary(
    int Drifted,
    int Restored,
    int SkippedGameMode,
    int AccessDenied,
    int SkippedCooldown,
    int Failed,
    bool SilentGameMode);

/// <summary>100% pure-function deterministic window matcher and drift geometry evaluator.</summary>
public static class WindowPositionEvaluator
{
    public static bool IsPositionTrackable(
        WindowInspectInfo window,
        WindowRescueSettings rescueSettings,
        IReadOnlyList<MonitorState> monitors,
        out string? exclusionReason)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(rescueSettings);
        rescueSettings.EnsureDefaultsIfNull();

        if (!window.IsVisible) { exclusionReason = "不可见窗口"; return false; }
        if (window.IsChild || ((long)window.Style & WindowRescueEvaluator.WsChild) != 0) { exclusionReason = "子窗口"; return false; }
        if (window.IsOwnProcess) { exclusionReason = "本程序窗口"; return false; }
        if (window.ShowCmd == WindowRescueEvaluator.SwHide) { exclusionReason = "隐藏状态"; return false; }
        if (window.IsCloaked) { exclusionReason = "系统/虚拟桌面隐藏 (Cloaked)"; return false; }
        if (((long)window.ExStyle & WindowRescueEvaluator.WsExToolWindow) != 0) { exclusionReason = "工具浮窗 (ToolWindow)"; return false; }
        if (((long)window.ExStyle & WindowRescueEvaluator.WsExNoActivate) != 0) { exclusionReason = "无激活浮窗 (NoActivate)"; return false; }
        if (rescueSettings.ExcludeOwnedWindows && window.HasOwner) { exclusionReason = "附属弹窗 (Owned)"; return false; }
        if (WindowRescueEvaluator.IsBuiltInProtectedClass(window.ClassName)) { exclusionReason = "系统壳层 / 输入法窗口"; return false; }
        if (WindowRescueEvaluator.IsBuiltInProtectedProcess(window.ProcessName)) { exclusionReason = "系统壳层宿主进程"; return false; }

        string normProcess = WindowRescueSettings.NormalizeProcessName(window.ProcessName);
        if (normProcess.Length > 0 && rescueSettings.IgnoredProcesses.Any(p =>
            StringComparer.OrdinalIgnoreCase.Equals(WindowRescueSettings.NormalizeProcessName(p), normProcess)))
        {
            exclusionReason = $"忽略进程（{normProcess}）";
            return false;
        }

        string trimmedClass = window.ClassName?.Trim() ?? "";
        if (trimmedClass.Length > 0 && rescueSettings.IgnoredClasses.Any(c =>
            StringComparer.OrdinalIgnoreCase.Equals(c?.Trim(), trimmedClass)))
        {
            exclusionReason = $"忽略类名（{trimmedClass}）";
            return false;
        }

        bool minimized = window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized;
        if (minimized)
        {
            if (window.NormalRect.Width <= 0 || window.NormalRect.Height <= 0
                || window.NormalRect.Left <= -10000 || window.NormalRect.Top <= -10000)
            {
                exclusionReason = "最小化窗口无有效还原坐标";
                return false;
            }
        }
        else
        {
            if (window.WindowRect.Width <= 0 || window.WindowRect.Height <= 0)
            {
                exclusionReason = "零尺寸辅助窗";
                return false;
            }
            if (!window.IsZoomed && WindowRescueEvaluator.IsFullscreenBounds(window.WindowRect, monitors))
            {
                exclusionReason = "全屏 / 无边框全屏窗口";
                return false;
            }
        }

        exclusionReason = null;
        return true;
    }

    /// <summary>
    /// Deterministic 3-pass 1-to-1 matching:
    /// Pass 1: Handle + ProcessId + ClassName
    /// Pass 2: Unique (ProcessName, ClassName, Title)
    /// Pass 3: Unique (ProcessName, ClassName)
    /// </summary>
    public static Dictionary<nint, WindowPositionEntry> MatchWindows(
        IReadOnlyList<WindowInspectInfo> liveWindows,
        IReadOnlyList<WindowPositionEntry> entries)
    {
        var matches = new Dictionary<nint, WindowPositionEntry>();
        if (liveWindows.Count == 0 || entries.Count == 0) return matches;

        var usedLive = new HashSet<int>();
        var usedEntries = new HashSet<int>();

        // Pass 1: exact Handle + ProcessId + ClassName
        for (int i = 0; i < liveWindows.Count; i++)
        {
            var live = liveWindows[i];
            if (live.Handle == IntPtr.Zero) continue;
            for (int j = 0; j < entries.Count; j++)
            {
                if (usedEntries.Contains(j)) continue;
                var entry = entries[j];
                if (entry.LastHandle != 0
                    && entry.Handle == live.Handle
                    && entry.ProcessId == live.ProcessId
                    && StringComparer.OrdinalIgnoreCase.Equals(entry.ClassName?.Trim(), live.ClassName?.Trim()))
                {
                    matches[live.Handle] = entry;
                    usedLive.Add(i);
                    usedEntries.Add(j);
                    break;
                }
            }
        }

        // Pass 2: unique 1-to-1 (ProcessName, ClassName, Title) among remaining
        static string KeyWithTitle(string proc, string cls, string title) =>
            $"{WindowRescueSettings.NormalizeProcessName(proc).ToUpperInvariant()}\u001f{(cls ?? "").Trim().ToUpperInvariant()}\u001f{(title ?? "").Trim()}";

        var liveByTitle = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < liveWindows.Count; i++)
        {
            if (usedLive.Contains(i)) continue;
            var live = liveWindows[i];
            if (string.IsNullOrWhiteSpace(live.Title)) continue;
            string key = KeyWithTitle(live.ProcessName, live.ClassName, live.Title);
            if (!liveByTitle.TryGetValue(key, out var list)) { list = new List<int>(1); liveByTitle[key] = list; }
            list.Add(i);
        }

        var entryByTitle = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < entries.Count; j++)
        {
            if (usedEntries.Contains(j)) continue;
            var entry = entries[j];
            if (string.IsNullOrWhiteSpace(entry.Title)) continue;
            string key = KeyWithTitle(entry.ProcessName, entry.ClassName, entry.Title);
            if (!entryByTitle.TryGetValue(key, out var list)) { list = new List<int>(1); entryByTitle[key] = list; }
            list.Add(j);
        }

        foreach (var (key, liveIdxList) in liveByTitle)
        {
            if (liveIdxList.Count != 1) continue;
            if (!entryByTitle.TryGetValue(key, out var entryIdxList) || entryIdxList.Count != 1) continue;
            int i = liveIdxList[0];
            int j = entryIdxList[0];
            matches[liveWindows[i].Handle] = entries[j];
            usedLive.Add(i);
            usedEntries.Add(j);
        }

        // Pass 3: unique 1-to-1 (ProcessName, ClassName) among BOTH total sets and remaining sets
        // Requiring total count == 1 prevents multi-instance apps (e.g. multiple Chrome windows) from swapping slots after partial Pass 2 matches.
        static string KeyProcClass(string proc, string cls) =>
            $"{WindowRescueSettings.NormalizeProcessName(proc).ToUpperInvariant()}\u001f{(cls ?? "").Trim().ToUpperInvariant()}";

        var totalLiveByProcClass = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (WindowInspectInfo live in liveWindows)
        {
            if (string.IsNullOrWhiteSpace(live.ProcessName) && string.IsNullOrWhiteSpace(live.ClassName)) continue;
            string key = KeyProcClass(live.ProcessName, live.ClassName);
            totalLiveByProcClass[key] = totalLiveByProcClass.GetValueOrDefault(key) + 1;
        }

        var totalEntryByProcClass = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (WindowPositionEntry entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.ProcessName) && string.IsNullOrWhiteSpace(entry.ClassName)) continue;
            string key = KeyProcClass(entry.ProcessName, entry.ClassName);
            totalEntryByProcClass[key] = totalEntryByProcClass.GetValueOrDefault(key) + 1;
        }

        var liveByProcClass = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < liveWindows.Count; i++)
        {
            if (usedLive.Contains(i)) continue;
            var live = liveWindows[i];
            if (string.IsNullOrWhiteSpace(live.ProcessName) && string.IsNullOrWhiteSpace(live.ClassName)) continue;
            string key = KeyProcClass(live.ProcessName, live.ClassName);
            if (!liveByProcClass.TryGetValue(key, out var list)) { list = new List<int>(1); liveByProcClass[key] = list; }
            list.Add(i);
        }

        var entryByProcClass = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int j = 0; j < entries.Count; j++)
        {
            if (usedEntries.Contains(j)) continue;
            var entry = entries[j];
            if (string.IsNullOrWhiteSpace(entry.ProcessName) && string.IsNullOrWhiteSpace(entry.ClassName)) continue;
            string key = KeyProcClass(entry.ProcessName, entry.ClassName);
            if (!entryByProcClass.TryGetValue(key, out var list)) { list = new List<int>(1); entryByProcClass[key] = list; }
            list.Add(j);
        }

        foreach (var (key, liveIdxList) in liveByProcClass)
        {
            if (liveIdxList.Count != 1) continue;
            if (!entryByProcClass.TryGetValue(key, out var entryIdxList) || entryIdxList.Count != 1) continue;
            if (totalLiveByProcClass.GetValueOrDefault(key) != 1 || totalEntryByProcClass.GetValueOrDefault(key) != 1) continue;
            int i = liveIdxList[0];
            int j = entryIdxList[0];
            matches[liveWindows[i].Handle] = entries[j];
            usedLive.Add(i);
            usedEntries.Add(j);
        }

        return matches;
    }

    public static WindowDriftEvaluation EvaluateDrift(
        WindowInspectInfo window,
        WindowPositionEntry? baseline,
        WindowPositionGuardSettings guardSettings,
        WindowRescueSettings rescueSettings,
        IReadOnlyList<MonitorState> monitors)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(guardSettings);
        ArgumentNullException.ThrowIfNull(rescueSettings);
        ArgumentNullException.ThrowIfNull(monitors);

        if (monitors.Count == 0)
            return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Excluded, 0, 0, 0, 0, false, null, false, false, "未检测到活动显示器");

        if (!IsPositionTrackable(window, rescueSettings, monitors, out string? exclusion))
            return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Excluded, 0, 0, 0, 0, false, null, false, false, exclusion ?? "已排除");

        bool minimized = window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized;
        if (!minimized)
        {
            WindowAnomalyKind layer1 = WindowRescueEvaluator.EvaluateAnomaly(window, rescueSettings, monitors, out string l1Reason);
            if (layer1 != WindowAnomalyKind.None)
                return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Layer1Anomaly, 0, 0, 0, 0, false, null, false, false, $"优先由异常恢复处理：{l1Reason}");
        }

        if (baseline is null)
            return new WindowDriftEvaluation(window, null, WindowDriftStatus.Untracked, 0, 0, 0, 0, false, null, false, false, "当前拓扑尚未记忆此窗口位置");

        int threshold = Math.Clamp(guardSettings.DriftThresholdPx, WindowPositionGuardSettings.MinDriftThresholdPx, WindowPositionGuardSettings.MaxDriftThresholdPx);
        bool isFixedSize = ((long)window.Style & WindowRescueEvaluator.WsThickFrame) == 0;
        bool syncSize = guardSettings.RestoreSizeAndMaximized && !isFixedSize;

        WinRect desiredRaw = baseline.NormalRect.IsEmpty ? baseline.WindowRect : baseline.NormalRect;
        if (!syncSize)
        {
            WinRect liveSizeRef = minimized ? window.NormalRect : window.WindowRect;
            if (!liveSizeRef.IsEmpty)
                desiredRaw = new WinRect(desiredRaw.Left, desiredRaw.Top, desiredRaw.Left + liveSizeRef.Width, desiredRaw.Top + liveSizeRef.Height);
        }
        WinRect targetRect = ClampRectToActiveMonitors(desiredRaw, monitors);

        // 1. Minimized window: only inspect/repair NormalPosition without popping up the window.
        if (minimized)
        {
            bool preserveRestoreToMax = guardSettings.RestoreSizeAndMaximized
                ? baseline.IsMaximized
                : window.RestoreToMaximized;
            if (!guardSettings.RestoreMinimizedNormalRect)
                return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Aligned, 0, 0, 0, 0, false, targetRect, preserveRestoreToMax, true, "已最小化（未启用还原位置同步）");

            int dx = window.NormalRect.Left - targetRect.Left;
            int dy = window.NormalRect.Top - targetRect.Top;
            int dw = syncSize ? window.NormalRect.Width - targetRect.Width : 0;
            int dh = syncSize ? window.NormalRect.Height - targetRect.Height : 0;
            bool restoreFlagMismatch = guardSettings.RestoreSizeAndMaximized && window.RestoreToMaximized != baseline.IsMaximized;
            bool drifted = restoreFlagMismatch || Math.Abs(dx) >= threshold || Math.Abs(dy) >= threshold || Math.Abs(dw) >= threshold || Math.Abs(dh) >= threshold;
            return drifted
                ? new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Drifted, dx, dy, dw, dh, restoreFlagMismatch, targetRect,
                    preserveRestoreToMax, PreserveMinimized: true,
                    $"最小化窗口还原位置漂移（当前 Normal {window.NormalRect.FormatCompact()} → 目标 {targetRect.FormatCompact()}）")
                : new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Aligned, dx, dy, dw, dh, false, targetRect,
                    preserveRestoreToMax, PreserveMinimized: true, "最小化窗口还原位置已对齐");
        }

        // 2. Baseline expects maximized state (and RestoreSizeAndMaximized is ON).
        if (baseline.IsMaximized && guardSettings.RestoreSizeAndMaximized)
        {
            MonitorState targetMon = FindMaximizedTargetMonitor(baseline, monitors);
            WinRect maxTargetRect = ClampRectToMonitor(desiredRaw, targetMon);
            MonitorState currentMon = WindowRescueEvaluator.FindPlacementMonitor(window.WindowRect, monitors);
            bool sameMonitor = SameMonitorGeometry(targetMon, currentMon);

            if (window.IsZoomed && sameMonitor)
            {
                return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Aligned, 0, 0, 0, 0, false, maxTargetRect,
                    TargetMaximized: true, PreserveMinimized: false, "已在目标屏幕保持最大化");
            }

            string reason = !window.IsZoomed
                ? "最大化窗口跌落为普通窗口，需恢复至目标屏幕最大化"
                : "最大化窗口偏离至其他屏幕，需移回目标屏幕最大化";
            return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Drifted,
                window.WindowRect.Left - maxTargetRect.Left, window.WindowRect.Top - maxTargetRect.Top, 0, 0,
                MaximizedMismatch: true, maxTargetRect, TargetMaximized: true, PreserveMinimized: false, reason);
        }

        // 3. Normal window (or maximized state changed back to normal when RestoreSizeAndMaximized is ON).
        if (!guardSettings.RestoreSizeAndMaximized && window.IsZoomed)
        {
            return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Aligned, 0, 0, 0, 0, false,
                targetRect, TargetMaximized: true, PreserveMinimized: false, "已最大化（未启用尺寸与最大化同步）");
        }

        bool maxMismatch = guardSettings.RestoreSizeAndMaximized && window.IsZoomed && !baseline.IsMaximized;
        int ndx = window.WindowRect.Left - targetRect.Left;
        int ndy = window.WindowRect.Top - targetRect.Top;
        int ndw = syncSize ? window.WindowRect.Width - targetRect.Width : 0;
        int ndh = syncSize ? window.WindowRect.Height - targetRect.Height : 0;

        bool isDrifted = maxMismatch
            || Math.Abs(ndx) >= threshold
            || Math.Abs(ndy) >= threshold
            || Math.Abs(ndw) >= threshold
            || Math.Abs(ndh) >= threshold;

        if (!isDrifted)
        {
            return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Aligned, ndx, ndy, ndw, ndh, false,
                targetRect, TargetMaximized: false, PreserveMinimized: false, "位置与大小已对齐");
        }

        string driftReason = maxMismatch
            ? $"窗口当前处于最大化，与已记录普通位置 {targetRect.FormatCompact()} 不一致"
            : $"窗口位置/尺寸漂移（当前 {window.WindowRect.FormatCompact()} → 目标 {targetRect.FormatCompact()}）";
        return new WindowDriftEvaluation(window, baseline, WindowDriftStatus.Drifted, ndx, ndy, ndw, ndh, maxMismatch,
            targetRect, TargetMaximized: false, PreserveMinimized: false, driftReason);
    }

    public static WinRect ClampRectToActiveMonitors(WinRect desired, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0) return desired;
        MonitorState primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        MonitorState bestMonitor = primary;
        long bestArea = 0;

        foreach (MonitorState monitor in monitors)
        {
            WinRect work = WinRect.FromRectangle(monitor.GetEffectiveWorkArea());
            long area = WinRect.Intersect(desired, work).Area;
            if (area > bestArea)
            {
                bestArea = area;
                bestMonitor = monitor;
            }
        }

        return ClampRectToMonitor(desired, bestMonitor);
    }

    public static MonitorState FindMaximizedTargetMonitor(WindowPositionEntry baseline, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0)
            throw new InvalidOperationException("未检测到活动显示器。");
        if (!baseline.IsMinimized && !baseline.WindowRect.IsEmpty
            && baseline.WindowRect.Left > -10000 && baseline.WindowRect.Top > -10000)
        {
            return WindowRescueEvaluator.FindPlacementMonitor(baseline.WindowRect, monitors);
        }
        if (!baseline.NormalRect.IsEmpty && baseline.NormalRect.Left > -10000 && baseline.NormalRect.Top > -10000)
            return WindowRescueEvaluator.FindPlacementMonitor(baseline.NormalRect, monitors);
        if (!string.IsNullOrWhiteSpace(baseline.MonitorDevice))
        {
            MonitorState? byDevice = monitors.FirstOrDefault(m => StringComparer.OrdinalIgnoreCase.Equals(m.Device, baseline.MonitorDevice));
            if (byDevice is not null) return byDevice;
        }
        return monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
    }

    public static WinRect ClampRectToMonitor(WinRect desired, MonitorState monitor)
    {
        WinRect targetWork = WinRect.FromRectangle(monitor.GetEffectiveWorkArea());
        int w = Math.Max(1, Math.Min(Math.Max(1, desired.Width), targetWork.Width));
        int h = Math.Max(1, Math.Min(Math.Max(1, desired.Height), targetWork.Height));
        int left = Math.Clamp(desired.Left, targetWork.Left, targetWork.Right - w);
        int top = Math.Clamp(desired.Top, targetWork.Top, targetWork.Bottom - h);
        return new WinRect(left, top, left + w, top + h);
    }

    public static bool SameMonitorGeometry(MonitorState a, MonitorState b) =>
        a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height;

    public static string NormalizePresetName(string? name)
    {
        string trimmed = name?.Trim() ?? "";
        if (trimmed.Length is < 1 or > 80 || trimmed.Any(char.IsControl))
            throw new InvalidDataException("请输入 1–80 个字符的预设名称，且不要包含换行或控制字符。");
        return trimmed;
    }

    public static string FormatMonitorsSummary(IReadOnlyList<MonitorState> monitors) =>
        monitors.Count == 0
            ? "0 屏"
            : string.Join(" + ", monitors.Select(m => $"{m.Width}×{m.Height}{(m.Primary ? "主" : "")}"));
}
