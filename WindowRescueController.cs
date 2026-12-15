using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>
/// Coordinates Layer 1 (anomaly rescue) and Layer 2 (WindowPositionController drift guard) over ONE shared IWindowSystem
/// and ONE set of low-frequency SetWinEventHook / RescueMessageSink handles.
/// v1.5.1: single-pass ScanAll enumeration, single InspectWindow sharing across layers, and async coalesced history persistence.
/// </summary>
internal sealed class WindowRescueController : IDisposable
{
    public const int MaxHistoryEntries = 200;
    public static readonly TimeSpan NormalCooldown = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan HungWindowCooldown = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AccessDeniedCooldown = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        MaxDepth = 16
    };

    private readonly LayoutStore store;
    private readonly IWindowSystem windowSystem;
    private readonly Func<DateTimeOffset> clock;
    private readonly bool enableTimers;
    private readonly string historyPath;
    private readonly Dictionary<nint, WinRect> validRectCache = new();
    private readonly Dictionary<nint, DateTimeOffset> cooldownUntil = new();
    private readonly List<WindowRescueRecord> history = new();
    private readonly System.Windows.Forms.Timer? stage1Timer;
    private readonly System.Windows.Forms.Timer? stage2Timer;
    private readonly System.Windows.Forms.Timer? stage3Timer;

    private List<WindowEvaluation> lastEvaluations = new();
    private WindowRescueSettings settings = new();
    private string pendingEnvironmentSource = "display-change";
    private int historyBatchDepth;
    private bool historyDirty;
    private bool disposed;
    private bool monitoringEnabled;
    private bool hooksConfigured;
    private bool positionGuardConfigured;
    private bool hotkeySuspended;
    private bool sweeping;

    public WindowRescueController(
        LayoutStore store,
        IWindowSystem windowSystem,
        Func<DateTimeOffset>? clock = null,
        bool enableTimers = true)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.windowSystem = windowSystem ?? throw new ArgumentNullException(nameof(windowSystem));
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.enableTimers = enableTimers;
        historyPath = Path.Combine(store.RootPath, "window-rescue-history.json");

        PositionGuard = new WindowPositionController(
            store,
            windowSystem,
            () => settings,
            AppendHistory,
            this.clock,
            enableTimers,
            StopSweepTimers,
            BeginHistoryBatch,
            EndHistoryBatch,
            UpdateValidRectCacheFromWindow);
        PositionGuard.StateChanged += RaiseStateChanged;
        PositionGuard.StatusMessage += msg => StatusMessage?.Invoke(msg);

        if (enableTimers)
        {
            stage1Timer = new System.Windows.Forms.Timer { Interval = 1500 };
            stage1Timer.Tick += (_, _) =>
            {
                stage1Timer.Stop();
                if (!disposed) RunScheduledSweep($"{pendingEnvironmentSource} (1.5s)");
            };
            stage2Timer = new System.Windows.Forms.Timer { Interval = 4000 };
            stage2Timer.Tick += (_, _) =>
            {
                stage2Timer.Stop();
                if (!disposed) RunScheduledSweep($"{pendingEnvironmentSource} (4.0s)");
            };
            stage3Timer = new System.Windows.Forms.Timer { Interval = 7500 };
            stage3Timer.Tick += (_, _) =>
            {
                stage3Timer.Stop();
                if (!disposed) RunScheduledSweep($"{pendingEnvironmentSource} (7.5s)");
            };
        }

        LoadHistory();
    }

    public event Action? StateChanged;
    public event Action<string, string, ToolTipIcon>? NotificationRequested;
    public event Action<string>? StatusMessage;
    internal event Action<string>? EnvironmentEventObserved;

    public WindowPositionController PositionGuard { get; }
    public WindowRescueSettings Settings => settings.Clone();
    public HotkeyState CurrentHotkeyState { get; private set; } = new(HotkeyStatus.Disabled, "", "未设置快捷键");
    public IReadOnlyList<WindowEvaluation> LastEvaluations => lastEvaluations;
    public IReadOnlyList<WindowRescueRecord> History => history;
    public bool IsGameModeActive { get; private set; }
    public int AnomalyCount => lastEvaluations.Count(e => e.Anomaly != WindowAnomalyKind.None);
    public int CombinedAlertCount => AnomalyCount + PositionGuard.DriftedCount;
    internal bool HasPendingSweepTimers =>
        (stage1Timer?.Enabled ?? false) || (stage2Timer?.Enabled ?? false) || (stage3Timer?.Enabled ?? false);

    public HotkeyState ApplySettings(WindowRescueSettings newSettings, bool applyHooksAndHotkey, WindowPositionGuardSettings? positionGuardSettings = null)
    {
        ArgumentNullException.ThrowIfNull(newSettings);
        settings = newSettings.Clone();
        settings.EnsureDefaultsIfNull();
        if (positionGuardSettings is not null)
        {
            positionGuardConfigured = true;
            PositionGuard.ApplySettings(positionGuardSettings);
        }

        if (!WindowHotkey.TryParse(settings.Hotkey, out WindowHotkey parsed, out string? error))
        {
            CurrentHotkeyState = new HotkeyState(HotkeyStatus.Invalid, settings.Hotkey, error ?? "快捷键格式无效");
            if (applyHooksAndHotkey) windowSystem.ApplyHotkey(WindowHotkey.Empty);
            RaiseStateChanged();
            return CurrentHotkeyState;
        }
        settings.Hotkey = parsed.Normalized;

        if (!applyHooksAndHotkey)
        {
            CurrentHotkeyState = parsed.IsEmpty
                ? new HotkeyState(HotkeyStatus.Disabled, "", "未设置快捷键")
                : new HotkeyState(HotkeyStatus.Registered, parsed.Normalized, $"已启用 {parsed.Normalized}");
            RaiseStateChanged();
            return CurrentHotkeyState;
        }

        hooksConfigured = true;
        bool needHooks = settings.Enabled || (positionGuardConfigured && PositionGuard.GuardSettings.Enabled);
        if (needHooks)
        {
            monitoringEnabled = windowSystem.StartMonitoring(
                OnWindowActivated,
                OnWindowLocationChanged,
                OnEnvironmentChanged,
                OnHotkeyPressed);
            CurrentHotkeyState = hotkeySuspended
                ? new HotkeyState(HotkeyStatus.Disabled, parsed.Normalized, "正在录制新快捷键…")
                : windowSystem.ApplyHotkey(parsed);
        }
        else
        {
            StopSweepTimers();
            windowSystem.StopMonitoring();
            monitoringEnabled = false;
            windowSystem.ApplyHotkey(WindowHotkey.Empty);
            CurrentHotkeyState = parsed.IsEmpty
                ? new HotkeyState(HotkeyStatus.Disabled, "", "未设置快捷键（守护已暂停）")
                : new HotkeyState(HotkeyStatus.Disabled, parsed.Normalized, $"已暂停守护（原快捷键 {parsed.Normalized}）");
        }

        RaiseStateChanged();
        return CurrentHotkeyState;
    }

    public void SetHotkeySuspended(bool suspended)
    {
        if (disposed || hotkeySuspended == suspended) return;
        hotkeySuspended = suspended;
        if (!hooksConfigured || (!settings.Enabled && !(positionGuardConfigured && PositionGuard.GuardSettings.Enabled))) return;

        if (suspended)
        {
            windowSystem.ApplyHotkey(WindowHotkey.Empty);
        }
        else if (WindowHotkey.TryParse(settings.Hotkey, out WindowHotkey parsed, out _))
        {
            CurrentHotkeyState = windowSystem.ApplyHotkey(parsed);
            RaiseStateChanged();
        }
    }

    /// <summary>Enumerates monitors and top-level windows ONCE and evaluates both Layer 1 and Layer 2.</summary>
    public IReadOnlyList<WindowEvaluation> ScanAll(bool updateCache = true, bool stageUntracked = true)
    {
        IReadOnlyList<MonitorState> monitors;
        IReadOnlyList<WindowInspectInfo> windows;
        try
        {
            monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0)
            {
                StatusMessage?.Invoke("当前未检测到活动显示器，稍后将重试扫描。");
                return lastEvaluations;
            }
            windows = windowSystem.EnumerateTopLevelWindows();
        }
        catch (Exception ex)
        {
            store.AppendActivityLog("[窗口扫描异常] " + ex.Message);
            StatusMessage?.Invoke("窗口扫描暂未完成：" + ex.Message);
            return lastEvaluations;
        }

        IsGameModeActive = settings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);

        var aliveHandles = new HashSet<nint>(windows.Count);
        var evaluations = new List<WindowEvaluation>(windows.Count);

        foreach (WindowInspectInfo window in windows)
        {
            aliveHandles.Add(window.Handle);
            WinRect? cached = validRectCache.TryGetValue(window.Handle, out WinRect cachedValue) ? cachedValue : null;

            WindowEvaluation eval = WindowRescueEvaluator.Evaluate(window, settings, monitors, cached);
            evaluations.Add(eval);

            if (updateCache && eval.Eligible && eval.Anomaly == WindowAnomalyKind.None && !window.IsZoomed
                && WindowRescueEvaluator.IsCacheQualityRect(window.WindowRect, monitors))
            {
                validRectCache[window.Handle] = window.WindowRect;
            }
        }

        PruneDeadHandles(aliveHandles);

        lastEvaluations = evaluations
            .OrderBy(e => e.Anomaly == WindowAnomalyKind.None ? 99 : (int)e.Anomaly)
            .ThenByDescending(e => e.Eligible)
            .ThenBy(e => e.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Window.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Pass the already-enumerated snapshot to Layer 2 (ZERO second enumeration, single StateChanged).
        PositionGuard.ScanDriftWithSnapshot(monitors, windows, stageUntracked: updateCache && stageUntracked, notify: false);
        RaiseStateChanged();
        return lastEvaluations;
    }

    public WindowRescueAttempt RescueSingleWindow(nint handle, string trigger, bool userInitiated) =>
        RescueSingleWindowCore(handle, trigger, userInitiated, fromBatch: false, conservativeAuto: false, cachedMonitors: null);

    public WindowRescueBatchSummary RescueAllAnomalies(
        string trigger,
        bool userInitiated,
        bool suppressToast = false,
        bool conservativeAuto = false) =>
        RescueAllAnomaliesCore(trigger, userInitiated, suppressToast, conservativeAuto, out _);

    private WindowRescueBatchSummary RescueAllAnomaliesCore(
        string trigger,
        bool userInitiated,
        bool suppressToast,
        bool conservativeAuto,
        out HashSet<nint> rescuedHandles)
    {
        rescuedHandles = new HashSet<nint>();
        if (sweeping)
            return new WindowRescueBatchSummary(0, 0, 0, 0, 0, IsGameModeActive);

        sweeping = true;
        BeginHistoryBatch();
        try
        {
            var evaluated = ScanAll(updateCache: true, stageUntracked: false);
            var anomalies = evaluated.Where(e => e.Anomaly != WindowAnomalyKind.None).ToList();
            IReadOnlyList<MonitorState> monitors;
            try { monitors = windowSystem.GetMonitors(); }
            catch (Exception ex)
            {
                store.AppendActivityLog("[批量召回获取显示器失败] " + ex.Message);
                return new WindowRescueBatchSummary(anomalies.Count, 0, 0, 0, anomalies.Count, IsGameModeActive);
            }

            bool silentGame = settings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);
            IsGameModeActive = silentGame;

            int detected = 0, rescued = 0, accessDenied = 0, skippedCooldown = 0, failed = 0;
            foreach (WindowEvaluation item in anomalies)
            {
                if (!userInitiated && !ShouldAutoRescue(item.Window, item.Anomaly, conservativeAuto))
                    continue;

                detected++;
                WindowRescueAttempt attempt = RescueSingleWindowCore(
                    item.Window.Handle, trigger, userInitiated, fromBatch: true, conservativeAuto: conservativeAuto, cachedMonitors: monitors);
                switch (attempt.Outcome)
                {
                    case WindowRescueOutcome.Rescued:
                        rescued++;
                        rescuedHandles.Add(item.Window.Handle);
                        break;
                    case WindowRescueOutcome.AccessDeniedUipi: accessDenied++; break;
                    case WindowRescueOutcome.SkippedCooldown: skippedCooldown++; break;
                    case WindowRescueOutcome.Failed:
                    case WindowRescueOutcome.VerificationFailed:
                    case WindowRescueOutcome.HungWindow:
                        failed++;
                        break;
                }
            }

            if (detected > 0) ScanAll(updateCache: true, stageUntracked: false);

            if (!suppressToast && !silentGame && settings.ShowRescueNotifications && (rescued > 0 || accessDenied > 0))
            {
                string msg = rescued > 0
                    ? $"已召回 {rescued} 个异常窗口" + (accessDenied > 0 ? $"，另有 {accessDenied} 个管理员窗口受 UIPI 限制。" : "。")
                    : $"{accessDenied} 个管理员权限异常窗口受 UIPI 限制，无法由普通权限移动。";
                NotificationRequested?.Invoke("异常窗口恢复", msg, accessDenied > 0 && rescued == 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }

            string status = detected == 0
                ? "扫描完成：未发现需要召回的异常窗口。"
                : $"召回完成：成功 {rescued}/{detected}" +
                  (accessDenied > 0 ? $"，提权受限 {accessDenied}" : "") +
                  (skippedCooldown > 0 ? $"，冷却跳过 {skippedCooldown}" : "") +
                  (failed > 0 ? $"，未完成 {failed}" : "") + "。";
            StatusMessage?.Invoke(status);

            return new WindowRescueBatchSummary(detected, rescued, accessDenied, skippedCooldown, failed, silentGame);
        }
        finally
        {
            EndHistoryBatch();
            sweeping = false;
        }
    }

    public (WindowRescueBatchSummary Rescue, WindowPositionBatchSummary Drift) RescueAndRestoreAll(
        string trigger,
        bool userInitiated,
        bool suppressToast = false,
        bool conservativeAuto = false)
    {
        BeginHistoryBatch();
        try
        {
            HashSet<nint> layer1Rescued = new();
            WindowRescueBatchSummary rescueSummary = settings.Enabled || userInitiated
                ? RescueAllAnomaliesCore(trigger, userInitiated, suppressToast: true, conservativeAuto: conservativeAuto, out layer1Rescued)
                : new WindowRescueBatchSummary(0, 0, 0, 0, 0, IsGameModeActive);

            WindowPositionBatchSummary driftSummary = PositionGuard.GuardSettings.Enabled
                && (userInitiated || PositionGuard.GuardSettings.AutoRestoreOnWakeOrDisplayChange)
                ? PositionGuard.RestoreDriftedWindows(trigger, userInitiated, skipHandles: layer1Rescued)
                : new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, IsGameModeActive);

            bool silentGame = rescueSummary.SilentGameMode || driftSummary.SilentGameMode;
            int totalRescued = rescueSummary.Rescued;
            int totalRestored = driftSummary.Restored;
            int totalDenied = rescueSummary.AccessDenied + driftSummary.AccessDenied;

            if (!suppressToast && !silentGame && settings.ShowRescueNotifications && (totalRescued > 0 || totalRestored > 0 || totalDenied > 0))
            {
                var parts = new List<string>(3);
                if (totalRescued > 0) parts.Add($"召回 {totalRescued} 个异常窗口");
                if (totalRestored > 0) parts.Add($"归位 {totalRestored} 个漂移窗口");
                if (totalDenied > 0) parts.Add($"另有 {totalDenied} 个管理员窗口受 UIPI 限制");
                NotificationRequested?.Invoke("窗口守护与防漂移", string.Join("，", parts) + "。",
                    totalDenied > 0 && totalRescued == 0 && totalRestored == 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }

            if (totalRescued > 0 || totalRestored > 0)
            {
                StatusMessage?.Invoke($"窗口处理完成：异常召回 {totalRescued} 个，防漂移归位 {totalRestored} 个。");
            }
            else if (userInitiated && rescueSummary.Detected == 0 && driftSummary.Drifted == 0)
            {
                StatusMessage?.Invoke("扫描完成：所有窗口位置正常，无异常或漂移。");
            }

            return (rescueSummary, driftSummary);
        }
        finally
        {
            EndHistoryBatch();
        }
    }

    public void ClearHistory()
    {
        history.Clear();
        PersistHistory();
        RaiseStateChanged();
    }

    internal WinRect? GetCachedValidRect(nint handle) =>
        validRectCache.TryGetValue(handle, out WinRect rect) ? rect : null;

    internal void SeedHistoryForPreview(IEnumerable<WindowRescueRecord> records)
    {
        history.Clear();
        history.AddRange(records.Take(MaxHistoryEntries));
        RaiseStateChanged();
    }

    internal void RunScheduledSweep(string trigger)
    {
        if (disposed) return;
        bool runLayer1 = settings.Enabled && settings.AutoRescueOnDisplayOrWake;
        bool runLayer2 = PositionGuard.GuardSettings.Enabled && PositionGuard.GuardSettings.AutoRestoreOnWakeOrDisplayChange;
        if (!runLayer1 && !runLayer2) return;

        BeginHistoryBatch();
        try
        {
            HashSet<nint> layer1Rescued = new();
            WindowRescueBatchSummary l1 = runLayer1
                ? RescueAllAnomaliesCore(trigger, userInitiated: false, suppressToast: true, conservativeAuto: true, out layer1Rescued)
                : new WindowRescueBatchSummary(0, 0, 0, 0, 0, IsGameModeActive);
            WindowPositionBatchSummary l2 = runLayer2
                ? PositionGuard.RestoreDriftedWindows(trigger, userInitiated: false, skipHandles: layer1Rescued)
                : new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, IsGameModeActive);

            bool silentGame = l1.SilentGameMode || l2.SilentGameMode;
            int totalDenied = l1.AccessDenied + l2.AccessDenied;
            if (!silentGame && settings.ShowRescueNotifications && (l1.Rescued > 0 || l2.Restored > 0 || totalDenied > 0))
            {
                var parts = new List<string>(3);
                if (l1.Rescued > 0) parts.Add($"召回 {l1.Rescued} 个异常窗口");
                if (l2.Restored > 0) parts.Add($"归位 {l2.Restored} 个漂移窗口");
                if (totalDenied > 0) parts.Add($"{totalDenied} 个管理员窗口受 UIPI 限制");
                NotificationRequested?.Invoke("窗口自动守护完成", string.Join("，", parts) + "。",
                    totalDenied > 0 && l1.Rescued == 0 && l2.Restored == 0 ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
        }
        catch (Exception ex) { store.AppendActivityLog($"[窗口恢复巡检异常] {trigger}: {ex.Message}"); }
        finally { EndHistoryBatch(); }
    }

    private WindowRescueAttempt RescueSingleWindowCore(
        nint handle,
        string trigger,
        bool userInitiated,
        bool fromBatch,
        bool conservativeAuto,
        IReadOnlyList<MonitorState>? cachedMonitors)
    {
        IReadOnlyList<MonitorState> monitors;
        try { monitors = cachedMonitors ?? windowSystem.GetMonitors(); }
        catch (Exception ex)
        {
            return new WindowRescueAttempt(WindowRescueOutcome.Failed, default, 0, "读取显示器失败：" + ex.Message);
        }
        if (monitors.Count == 0)
            return new WindowRescueAttempt(WindowRescueOutcome.Failed, default, 0, "未检测到活动显示器。");

        WindowInspectInfo? window = windowSystem.InspectWindow(handle, monitors, fastSkipIneligible: false);
        if (window is null)
            return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "目标窗口已关闭。");

        bool eligible = WindowRescueEvaluator.IsEligibleWindow(window, settings, monitors, out string? exclusion);
        if (!eligible)
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedExcluded, window.WindowRect, 0, exclusion ?? "窗口在排除范围内，禁止移动。");

        WindowAnomalyKind anomaly = WindowRescueEvaluator.EvaluateAnomaly(window, settings, monitors, out string reason);
        if (anomaly == WindowAnomalyKind.None)
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedNormal, window.WindowRect, 0, $"窗口正常（{reason}），已拒绝移动。");

        if (!userInitiated && !ShouldAutoRescue(window, anomaly, conservativeAuto))
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedExcluded, window.WindowRect, 0, "保守自动巡检已跳过（无历史屏内记录，可通过手动扫描或快捷键召回）。");

        DateTimeOffset now = clock();
        if (!userInitiated && cooldownUntil.TryGetValue(handle, out DateTimeOffset until) && now < until)
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedCooldown, window.WindowRect, 0, "窗口处于防抖冷却期，已跳过。");

        bool silentGame = settings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);
        IsGameModeActive = silentGame;

        WinRect? preferred = validRectCache.TryGetValue(handle, out WinRect cachedRect)
            ? cachedRect
            : PositionGuard.TryGetBaselineRect(window, monitors);
        WinRect target = WindowRescueEvaluator.ComputeRescueTarget(window, anomaly, preferred, monitors);

        bool activate = userInitiated && !silentGame;
        WindowRescueAttempt attempt = windowSystem.RescueWindow(window, target, activate, monitors, settings);

        TimeSpan cooldown = attempt.Outcome switch
        {
            WindowRescueOutcome.AccessDeniedUipi => AccessDeniedCooldown,
            WindowRescueOutcome.HungWindow => HungWindowCooldown,
            _ => NormalCooldown
        };
        cooldownUntil[handle] = now + cooldown;

        if (attempt.Outcome == WindowRescueOutcome.Rescued
            && !attempt.AfterRect.IsEmpty
            && WindowRescueEvaluator.IsCacheQualityRect(attempt.AfterRect, monitors))
        {
            validRectCache[handle] = attempt.AfterRect;
        }

        var record = new WindowRescueRecord(
            Timestamp: now,
            Trigger: trigger,
            ProcessName: string.IsNullOrWhiteSpace(window.ProcessName) ? $"PID:{window.ProcessId}" : window.ProcessName,
            ClassName: window.ClassName,
            Title: string.IsNullOrWhiteSpace(window.Title) ? "(无标题)" : window.Title,
            Anomaly: anomaly,
            BeforeRect: window.WindowRect,
            AfterRect: attempt.AfterRect,
            Outcome: attempt.Outcome,
            Details: attempt.Details);
        AppendHistory(record);

        if (attempt.Outcome == WindowRescueOutcome.Rescued)
        {
            store.AppendActivityLog($"[窗口恢复] {trigger} | {record.ProcessName} ({record.Title}) | {WindowRescueEvaluator.AnomalyDisplayName(anomaly)} | {record.BeforeRect.FormatCompact()} -> {record.AfterRect.FormatCompact()}");
            if (!fromBatch && !silentGame && settings.ShowRescueNotifications && !userInitiated)
            {
                NotificationRequested?.Invoke(
                    "已自动召回异常窗口",
                    $"{record.ProcessName}（{WindowRescueEvaluator.AnomalyDisplayName(anomaly)}）已安全移回可见区域。",
                    ToolTipIcon.Info);
            }
        }
        else if (attempt.Outcome is WindowRescueOutcome.AccessDeniedUipi or WindowRescueOutcome.VerificationFailed or WindowRescueOutcome.Failed or WindowRescueOutcome.HungWindow)
        {
            store.AppendActivityLog($"[窗口恢复未完成] {trigger} | {record.ProcessName} ({record.Title}) | {attempt.Outcome} | {attempt.Details}");
        }

        if (!fromBatch)
        {
            if (userInitiated) ScanAll(updateCache: true, stageUntracked: false);
            else RaiseStateChanged();
        }

        return attempt;
    }

    private bool ShouldAutoRescue(WindowInspectInfo window, WindowAnomalyKind anomaly, bool conservativeAuto)
    {
        bool hasCache = validRectCache.TryGetValue(window.Handle, out WinRect cached);

        if (anomaly == WindowAnomalyKind.FlatBarCollapsed)
            return hasCache && cached.Height >= 360;

        if (!conservativeAuto)
            return true;

        if (hasCache) return true;
        if (anomaly == WindowAnomalyKind.DeadlockMinus32000)
        {
            long style = window.Style;
            bool isMainWindow = (style & WindowRescueEvaluator.WsCaption) == WindowRescueEvaluator.WsCaption
                || (style & WindowRescueEvaluator.WsThickFrame) != 0;
            return isMainWindow;
        }
        return false;
    }

    private void OnWindowActivated(nint hwnd, string source)
    {
        if (disposed) return;
        try
        {
            var monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0) return;

            // Single InspectWindow shared by both Layer 1 and Layer 2.
            WindowInspectInfo? window = windowSystem.InspectWindow(hwnd, monitors, fastSkipIneligible: true);
            if (window is null) return;

            if (settings.Enabled && settings.RescueOnActivate)
            {
                WindowAnomalyKind anomaly = WindowRescueEvaluator.EvaluateAnomaly(window, settings, monitors, out _);
                if (anomaly != WindowAnomalyKind.None)
                {
                    if (ShouldAutoRescue(window, anomaly, conservativeAuto: false))
                    {
                        RescueSingleWindowCore(hwnd, source == "foreground" ? "激活拦截" : "恢复最小化拦截",
                            userInitiated: false, fromBatch: false, conservativeAuto: false, cachedMonitors: monitors);
                    }
                    return;
                }
                if (!window.IsZoomed
                    && WindowRescueEvaluator.IsEligibleWindow(window, settings, monitors, out _)
                    && WindowRescueEvaluator.IsCacheQualityRect(window.WindowRect, monitors))
                {
                    validRectCache[hwnd] = window.WindowRect;
                }
            }

            PositionGuard.OnWindowActivated(window, monitors);
        }
        catch (Exception ex) { store.AppendActivityLog($"[窗口激活监测异常] {ex.Message}"); }
    }

    private void OnWindowLocationChanged(nint hwnd, bool fromMoveSizeEnd)
    {
        if (disposed) return;
        try
        {
            var monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0) return;

            // Single InspectWindow shared by both Layer 1 cache and Layer 2 position guard.
            WindowInspectInfo? window = windowSystem.InspectWindow(hwnd, monitors, fastSkipIneligible: true);
            if (window is null) return;

            UpdateValidRectCacheFromWindow(window, monitors);

            PositionGuard.OnWindowLocationChanged(window, monitors, fromMoveSizeEnd);
        }
        catch (Exception) { /* Transient errors during window teardown are ignored. */ }
    }

    private void UpdateValidRectCacheFromWindow(WindowInspectInfo window, IReadOnlyList<MonitorState> monitors)
    {
        if (settings.Enabled
            && !window.IsZoomed
            && WindowRescueEvaluator.IsEligibleWindow(window, settings, monitors, out _)
            && WindowRescueEvaluator.EvaluateAnomaly(window, settings, monitors, out _) == WindowAnomalyKind.None
            && WindowRescueEvaluator.IsCacheQualityRect(window.WindowRect, monitors))
        {
            validRectCache[window.Handle] = window.WindowRect;
        }
    }

    private void OnEnvironmentChanged(string source)
    {
        if (disposed) return;
        EnvironmentEventObserved?.Invoke(source);
        bool allowSweep = PositionGuard.HandleEnvironmentEvent(source);
        if (!allowSweep)
        {
            StopSweepTimers();
            return;
        }

        bool needSweep = (settings.Enabled && settings.AutoRescueOnDisplayOrWake)
            || (PositionGuard.GuardSettings.Enabled && PositionGuard.GuardSettings.AutoRestoreOnWakeOrDisplayChange);
        if (!needSweep) return;

        pendingEnvironmentSource = source switch
        {
            "display-change" => "屏幕切换巡检",
            "dpi-changed" => "DPI 变更巡检",
            "power-resume" => "休眠唤醒巡检",
            "display-power-on" => "显示器唤醒巡检",
            "session-change" => "远程/解锁巡检",
            "workarea-change" => "工作区变更巡检",
            _ => "环境变化巡检"
        };
        if (stage1Timer is not null && stage2Timer is not null && stage3Timer is not null)
        {
            StopSweepTimers();
            stage1Timer.Start();
            stage2Timer.Start();
            stage3Timer.Start();
        }
    }

    private void OnHotkeyPressed()
    {
        if (disposed || (!settings.Enabled && !(positionGuardConfigured && PositionGuard.GuardSettings.Enabled))) return;
        try { RescueAndRestoreAll("全局快捷键", userInitiated: true, suppressToast: false); }
        catch (Exception ex) { store.AppendActivityLog($"[全局快捷键召回异常] {ex.Message}"); }
    }

    private void StopSweepTimers()
    {
        stage1Timer?.Stop();
        stage2Timer?.Stop();
        stage3Timer?.Stop();
    }

    private void BeginHistoryBatch() => historyBatchDepth++;

    private void EndHistoryBatch()
    {
        if (historyBatchDepth > 0) historyBatchDepth--;
        if (historyBatchDepth == 0 && historyDirty)
        {
            historyDirty = false;
            PersistHistory();
        }
    }

    private void PruneDeadHandles(HashSet<nint> aliveHandles)
    {
        foreach (nint key in validRectCache.Keys.Where(k => !aliveHandles.Contains(k)).ToArray())
            validRectCache.Remove(key);
        DateTimeOffset now = clock();
        foreach (var pair in cooldownUntil.Where(p => !aliveHandles.Contains(p.Key) || now >= p.Value).ToArray())
            cooldownUntil.Remove(pair.Key);
    }

    private void AppendHistory(WindowRescueRecord record)
    {
        history.Insert(0, record);
        if (history.Count > MaxHistoryEntries)
            history.RemoveRange(MaxHistoryEntries, history.Count - MaxHistoryEntries);
        if (historyBatchDepth > 0) historyDirty = true;
        else PersistHistory();
    }

    private void LoadHistory()
    {
        if (!File.Exists(historyPath)) return;
        try
        {
            using var stream = new FileStream(historyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 2 or > 8 * 1024 * 1024)
                throw new InvalidDataException("历史日志文件为空或超过 8 MB。");
            var loaded = JsonSerializer.Deserialize<List<WindowRescueRecord>>(stream, HistoryJsonOptions)
                ?? throw new InvalidDataException("历史日志文件解析为空。");
            history.Clear();
            history.AddRange(loaded.Take(MaxHistoryEntries));
        }
        catch (Exception ex)
        {
            string? backupPath = TryBackupCorruptHistory();
            store.AppendActivityLog(backupPath is not null
                ? $"读取异常窗口召回历史失败，已将原损坏文件备份至 {Path.GetFileName(backupPath)}：{ex.Message}"
                : $"读取异常窗口召回历史失败：{ex.Message}");
        }
    }

    private string? TryBackupCorruptHistory()
    {
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string suffix = Guid.NewGuid().ToString("N")[..6];
            string backup = Path.Combine(store.RootPath, $"window-rescue-history.corrupt-{stamp}-{suffix}.json");
            File.Copy(historyPath, backup, overwrite: false);
            return backup;
        }
        catch { return null; }
    }

    private void PersistHistory(bool forceSync = false)
    {
        try
        {
            string json = JsonSerializer.Serialize(history, HistoryJsonOptions);
            if (enableTimers && !forceSync)
            {
                store.AsyncWriter.EnqueueText(historyPath, json,
                    ex => store.AppendActivityLog("异步保存异常窗口召回历史失败：" + ex.Message));
            }
            else
            {
                LayoutStore.AtomicWriteText(historyPath, json);
            }
        }
        catch (Exception ex)
        {
            store.AppendActivityLog("保存异常窗口召回历史失败：" + ex.Message);
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopSweepTimers();
        stage1Timer?.Dispose();
        stage2Timer?.Dispose();
        stage3Timer?.Dispose();
        PositionGuard.StateChanged -= RaiseStateChanged;
        PositionGuard.Dispose();
        if (historyDirty)
        {
            historyDirty = false;
            PersistHistory();
        }
        if (enableTimers) store.FlushAsyncWrites(TimeSpan.FromMilliseconds(1000));
        if (monitoringEnabled)
        {
            windowSystem.StopMonitoring();
            monitoringEnabled = false;
        }
        windowSystem.Dispose();
    }
}
