using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>
/// Layer 2 Window Drift Guard & Position/Size Memory Controller.
/// Shares IWindowSystem and low-frequency WinEvent/MessageSink hooks with WindowRescueController.
/// v1.5.1: zero 250ms polling (exact-deadline dynamic timer), zero enumeration before due, zero-enum OnWindowActivated fast path,
/// unchanged-rect NO-OP check, lightweight 2s single-HWND foreground snap watcher, and non-blocking async atomic persistence.
/// </summary>
internal sealed class WindowPositionController : IDisposable
{
    public static readonly TimeSpan MoveSizeEndDelay = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan LocationChangeDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan WakeFreezeDuration = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan RestoreCooldown = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan HungCooldown = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan AccessDeniedCooldown = TimeSpan.FromSeconds(60);
    public const int MaxAutoRestoresPerRound = 2;

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        MaxDepth = 24
    };

    private sealed record StagedWindowMove(
        nint Handle,
        WindowInspectInfo Snapshot,
        string TopologyKey,
        bool FromMoveSizeEnd,
        DateTimeOffset CommitAt,
        bool OnlyIfUntracked = false);

    private readonly LayoutStore store;
    private readonly IWindowSystem windowSystem;
    private readonly Func<WindowRescueSettings> getRescueSettings;
    private readonly Action<WindowRescueRecord> recordSharedHistory;
    private readonly Action? onUndoStopSweepTimers;
    private readonly Action? beginHistoryBatch;
    private readonly Action? endHistoryBatch;
    private readonly Action<WindowInspectInfo, IReadOnlyList<MonitorState>>? onPolledWindowChanged;
    private readonly Func<DateTimeOffset> clock;
    private readonly bool enableTimers;
    private readonly string positionsPath;
    private readonly Dictionary<nint, StagedWindowMove> stagedSnapshot = new();
    private readonly Dictionary<nint, (DateTimeOffset Until, WindowRescueOutcome Reason)> cooldownUntil = new();
    private readonly Dictionary<nint, int> autoRestoreCountThisRound = new();
    private readonly Dictionary<nint, DateTimeOffset> userPinnedUntil = new();
    private readonly Dictionary<nint, DateTimeOffset> programmaticIgnoreUntil = new();
    private readonly System.Windows.Forms.Timer? stageCommitTimer;
    private readonly System.Windows.Forms.Timer? persistDebounceTimer;
    private readonly System.Windows.Forms.Timer? foregroundWatchTimer;

    private WindowPositionsDocument document = new();
    private WindowPositionGuardSettings guardSettings = new();
    private List<WindowDriftEvaluation> lastEvaluations = new();
    private List<MonitorState> lastMonitors = new();
    private string currentTopologyKey = "";
    private bool isDisplayOffOrLocked;
    private DateTimeOffset captureFrozenUntil = DateTimeOffset.MinValue;
    private WindowUndoBatch? lastManualUndoBatch;
    private WindowUndoBatch? lastAutoUndoBatch;
    private nint polledFgHandle;
    private WinRect polledFgRect;
    private bool polledFgZoomed;
    private bool dirty;
    private bool restoring;
    private bool disposed;

    public WindowPositionController(
        LayoutStore store,
        IWindowSystem windowSystem,
        Func<WindowRescueSettings> getRescueSettings,
        Action<WindowRescueRecord> recordSharedHistory,
        Func<DateTimeOffset>? clock = null,
        bool enableTimers = true,
        Action? onUndoStopSweepTimers = null,
        Action? beginHistoryBatch = null,
        Action? endHistoryBatch = null,
        Action<WindowInspectInfo, IReadOnlyList<MonitorState>>? onPolledWindowChanged = null)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.windowSystem = windowSystem ?? throw new ArgumentNullException(nameof(windowSystem));
        this.getRescueSettings = getRescueSettings ?? throw new ArgumentNullException(nameof(getRescueSettings));
        this.recordSharedHistory = recordSharedHistory ?? throw new ArgumentNullException(nameof(recordSharedHistory));
        this.clock = clock ?? (() => DateTimeOffset.Now);
        this.enableTimers = enableTimers;
        this.onUndoStopSweepTimers = onUndoStopSweepTimers;
        this.beginHistoryBatch = beginHistoryBatch;
        this.endHistoryBatch = endHistoryBatch;
        this.onPolledWindowChanged = onPolledWindowChanged;
        positionsPath = Path.Combine(store.RootPath, "window-positions.json");

        if (enableTimers)
        {
            // Dynamic exact-deadline timer: NEVER polls on a fixed 250ms loop.
            stageCommitTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            stageCommitTimer.Tick += (_, _) =>
            {
                stageCommitTimer.Stop();
                if (!disposed) ProcessStagedCommits();
            };
            persistDebounceTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            persistDebounceTimer.Tick += (_, _) =>
            {
                persistDebounceTimer.Stop();
                if (!disposed && dirty) PersistDocumentNow();
            };
            foregroundWatchTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            foregroundWatchTimer.Tick += (_, _) =>
            {
                if (!disposed) PollForegroundWindowChange();
            };
        }

        LoadDocument();
    }

    public event Action? StateChanged;
    public event Action<string>? StatusMessage;

    public WindowPositionGuardSettings GuardSettings => guardSettings.Clone();
    public IReadOnlyList<WindowDriftEvaluation> LastEvaluations => lastEvaluations;
    public IReadOnlyList<WindowPositionPreset> Presets => document.Presets;
    public IReadOnlyList<MonitorState> LastMonitors => lastMonitors;
    public string CurrentTopologyKey => currentTopologyKey;
    public bool IsDisplayOffOrLocked => isDisplayOffOrLocked;
    public DateTimeOffset CaptureFrozenUntil => captureFrozenUntil;
    public int StagedCount => stagedSnapshot.Count;
    internal bool StageCommitTimerEnabled => stageCommitTimer?.Enabled ?? false;
    internal int StageCommitTimerInterval => stageCommitTimer?.Interval ?? 0;
    public bool HasBaselineForCurrentTopology =>
        !string.IsNullOrEmpty(currentTopologyKey) && document.TopologyBaselines.ContainsKey(currentTopologyKey);
    public int TrackedCount =>
        !string.IsNullOrEmpty(currentTopologyKey) && document.TopologyBaselines.TryGetValue(currentTopologyKey, out var b)
            ? b.Windows.Count : 0;
    public int DriftedCount => lastEvaluations.Count(e => e.Status == WindowDriftStatus.Drifted);
    public WindowUndoBatch? LastManualUndoBatch => lastManualUndoBatch;
    public WindowUndoBatch? LastAutoUndoBatch => lastAutoUndoBatch;
    public WindowUndoBatch? LastUndoBatch => lastManualUndoBatch ?? lastAutoUndoBatch;
    public bool HasUndoBatch => LastUndoBatch is { Items.Count: > 0 };

    public void ApplySettings(WindowPositionGuardSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        guardSettings = settings.Clone();
        guardSettings.DriftThresholdPx = Math.Clamp(
            guardSettings.DriftThresholdPx,
            WindowPositionGuardSettings.MinDriftThresholdPx,
            WindowPositionGuardSettings.MaxDriftThresholdPx);

        if (!guardSettings.Enabled || guardSettings.LockBaseline || !guardSettings.AutoTrackUserMoves)
        {
            stagedSnapshot.Clear();
            stageCommitTimer?.Stop();
        }
        UpdateForegroundWatchTimerState();
        RaiseStateChanged();
    }

    /// <summary>Handles environment transitions forwarded from the shared RescueMessageSink. Returns true when wake sweep should be scheduled.</summary>
    public bool HandleEnvironmentEvent(string source)
    {
        if (disposed) return false;
        DateTimeOffset now = clock();

        if (source == "session-lock")
        {
            if (!isDisplayOffOrLocked && now >= captureFrozenUntil && stagedSnapshot.Count > 0 && CanAutoUpdateBaseline(now))
                FlushValidStagedBeforeLock(now);

            isDisplayOffOrLocked = true;
            stagedSnapshot.Clear();
            stageCommitTimer?.Stop();
            ResetPolledForeground();
            UpdateForegroundWatchTimerState();
            RaiseStateChanged();
            return false;
        }

        if (source is "display-power-off" or "power-suspend")
        {
            isDisplayOffOrLocked = true;
            stagedSnapshot.Clear();
            stageCommitTimer?.Stop();
            ResetPolledForeground();
            UpdateForegroundWatchTimerState();
            RaiseStateChanged();
            return false;
        }

        if (source is "display-power-on" or "power-resume" or "session-change")
        {
            isDisplayOffOrLocked = false;
        }

        stagedSnapshot.Clear();
        stageCommitTimer?.Stop();
        ResetPolledForeground();
        DateTimeOffset freezeTarget = now + WakeFreezeDuration;
        if (freezeTarget > captureFrozenUntil) captureFrozenUntil = freezeTarget;

        foreach (nint key in cooldownUntil.Where(kv => kv.Value.Reason is not (WindowRescueOutcome.AccessDeniedUipi or WindowRescueOutcome.HungWindow))
            .Select(kv => kv.Key).ToArray())
        {
            cooldownUntil.Remove(key);
        }
        autoRestoreCountThisRound.Clear();
        userPinnedUntil.Clear();

        UpdateForegroundWatchTimerState();
        RaiseStateChanged();
        return !isDisplayOffOrLocked;
    }

    /// <summary>Compatibility overload: inspects hwnd once and delegates to the pre-inspected handler.</summary>
    public void OnWindowLocationChanged(nint hwnd, bool fromMoveSizeEnd)
    {
        if (disposed || restoring) return;
        DateTimeOffset now = clock();
        if (!CanAcceptLocationEventPreInspect(hwnd, fromMoveSizeEnd, now)) return;

        IReadOnlyList<MonitorState> monitors;
        try { monitors = windowSystem.GetMonitors(); }
        catch { return; }
        if (monitors.Count == 0) return;

        WindowInspectInfo? window = windowSystem.InspectWindow(hwnd, monitors, fastSkipIneligible: true);
        if (window is null) return;
        OnWindowLocationChanged(window, monitors, fromMoveSizeEnd);
    }

    /// <summary>Zero-duplicate-inspect location handler called from WindowRescueController.</summary>
    public void OnWindowLocationChanged(WindowInspectInfo window, IReadOnlyList<MonitorState> monitors, bool fromMoveSizeEnd)
    {
        if (disposed || restoring || monitors.Count == 0) return;
        DateTimeOffset now = clock();
        nint hwnd = window.Handle;
        if (!CanAcceptLocationEventPreInspect(hwnd, fromMoveSizeEnd, now)) return;

        if (window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized) return;

        WindowRescueSettings rescueSettings = getRescueSettings();
        if (!WindowPositionEvaluator.IsPositionTrackable(window, rescueSettings, monitors, out _)) return;
        if (WindowRescueEvaluator.EvaluateAnomaly(window, rescueSettings, monitors, out _) != WindowAnomalyKind.None) return;

        string topoKey = LayoutStore.TopologyKey(monitors);

        // Pass-1 unchanged-rect NO-OP fast path: if window matches its remembered baseline exactly,
        // skip staging (and cancel any obsolete staged move back to baseline).
        if (FindPass1BaselineEntry(topoKey, window) is { } existing && MatchesBaselineExactly(window, existing))
        {
            if (stagedSnapshot.Remove(hwnd))
                RescheduleStageCommitTimer(now);
            return;
        }

        bool duringWakeFreeze = now < captureFrozenUntil;
        if (duringWakeFreeze)
        {
            userPinnedUntil[hwnd] = captureFrozenUntil + TimeSpan.FromSeconds(2);
            DateTimeOffset deferredCommit = now + MoveSizeEndDelay;
            DateTimeOffset postFreeze = captureFrozenUntil + TimeSpan.FromMilliseconds(500);
            if (postFreeze > deferredCommit) deferredCommit = postFreeze;
            stagedSnapshot[hwnd] = new StagedWindowMove(hwnd, window, topoKey, FromMoveSizeEnd: true, deferredCommit);
            RescheduleStageCommitTimer(now);
            return;
        }

        if (!fromMoveSizeEnd
            && stagedSnapshot.TryGetValue(hwnd, out StagedWindowMove? prev)
            && prev.FromMoveSizeEnd
            && prev.TopologyKey == topoKey
            && prev.Snapshot.WindowRect == window.WindowRect)
        {
            return;
        }

        TimeSpan delay = fromMoveSizeEnd ? MoveSizeEndDelay : LocationChangeDelay;
        stagedSnapshot[hwnd] = new StagedWindowMove(hwnd, window, topoKey, fromMoveSizeEnd, now + delay);
        RescheduleStageCommitTimer(now);
    }

    /// <summary>Compatibility overload: inspects hwnd once and delegates to the zero-desktop-enum fast path.</summary>
    public void OnWindowActivated(nint hwnd, IReadOnlyList<MonitorState> monitors)
    {
        if (disposed || restoring || monitors.Count == 0) return;
        DateTimeOffset now = clock();
        if (!CanAutoUpdateBaseline(now)) return;
        if (stagedSnapshot.ContainsKey(hwnd)) return;
        if (programmaticIgnoreUntil.TryGetValue(hwnd, out DateTimeOffset ignUntil) && now < ignUntil) return;

        WindowInspectInfo? window = windowSystem.InspectWindow(hwnd, monitors, fastSkipIneligible: true);
        if (window is null) return;
        OnWindowActivated(window, monitors);
    }

    /// <summary>
    /// Zero full-desktop-enumeration activation fast path.
    /// Pass-1 hit returns immediately (0 enumerations); Pass-1 miss checks in-memory baseline.Windows only
    /// and either skips (already-known drifted restarted window) or stages for 5.0s quiet full-list reconciliation.
    /// </summary>
    public void OnWindowActivated(WindowInspectInfo window, IReadOnlyList<MonitorState> monitors)
    {
        if (disposed || restoring || monitors.Count == 0) return;
        DateTimeOffset now = clock();
        if (!CanAutoUpdateBaseline(now)) return;

        nint hwnd = window.Handle;
        if (stagedSnapshot.ContainsKey(hwnd)) return;
        if (programmaticIgnoreUntil.TryGetValue(hwnd, out DateTimeOffset ignUntil) && now < ignUntil) return;
        if (window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized) return;

        WindowRescueSettings rescueSettings = getRescueSettings();
        if (!WindowPositionEvaluator.IsPositionTrackable(window, rescueSettings, monitors, out _)) return;
        if (WindowRescueEvaluator.EvaluateAnomaly(window, rescueSettings, monitors, out _) != WindowAnomalyKind.None) return;

        string topoKey = LayoutStore.TopologyKey(monitors);
        if (document.TopologyBaselines.TryGetValue(topoKey, out TopologyBaseline? baseline))
        {
            // Fast Path 1: exact Pass-1 (Handle + PID + ClassName) hit -> already tracked, zero enumerations!
            if (FindPass1InEntries(baseline.Windows, window) is not null)
                return;

            // Fast Path 2: in-memory + O(1) IsWindowAlive check (NEVER call EnumerateTopLevelWindows on foreground switch!).
            // Skip ONLY when a dead-handle Pass-2 (exact title) or dead-handle unique Pass-3 (proc+class) baseline entry exists
            // (restarted known window whose baseline must be preserved for drift restore).
            // When all matching baseline entries still have live handles, this is a newly opened multi-instance window -> stage it!
            string normProc = WindowRescueSettings.NormalizeProcessName(window.ProcessName);
            string normCls = window.ClassName?.Trim() ?? "";
            string normTitle = window.Title?.Trim() ?? "";
            var sameProcClass = baseline.Windows.Where(e =>
                StringComparer.OrdinalIgnoreCase.Equals(WindowRescueSettings.NormalizeProcessName(e.ProcessName), normProc)
                && StringComparer.OrdinalIgnoreCase.Equals(e.ClassName?.Trim(), normCls)).ToList();
            if (sameProcClass.Count > 0)
            {
                bool hasDeadExactTitle = !string.IsNullOrEmpty(normTitle) && sameProcClass.Any(e =>
                    StringComparer.Ordinal.Equals(e.Title?.Trim(), normTitle)
                    && !windowSystem.IsWindowAlive((nint)e.LastHandle));
                bool isDeadUniquePass3 = sameProcClass.Count == 1
                    && !windowSystem.IsWindowAlive((nint)sameProcClass[0].LastHandle);
                if (hasDeadExactTitle || isDeadUniquePass3)
                    return;
            }
        }

        stagedSnapshot[hwnd] = new StagedWindowMove(hwnd, window, topoKey, FromMoveSizeEnd: false, now + LocationChangeDelay, OnlyIfUntracked: true);
        RescheduleStageCommitTimer(now);
    }

    /// <summary>
    /// Lightweight 2s single-HWND poll detecting Win+Arrow snaps or Maximize/Restore button clicks
    /// without needing a high-frequency global EVENT_OBJECT_LOCATIONCHANGE hook.
    /// When foreground bounds are unchanged, performs ZERO InspectWindow calls.
    /// </summary>
    public bool PollForegroundWindowChange()
    {
        if (disposed || restoring) return false;
        DateTimeOffset now = clock();
        if (!CanAutoUpdateBaseline(now))
        {
            ResetPolledForeground();
            return false;
        }

        if (!windowSystem.TryGetForegroundWindowBounds(out nint hwnd, out WinRect rect, out bool zoomed, out bool iconic)
            || hwnd == IntPtr.Zero || iconic || rect.IsEmpty)
        {
            ResetPolledForeground();
            return false;
        }

        if (hwnd != polledFgHandle)
        {
            polledFgHandle = hwnd;
            polledFgRect = rect;
            polledFgZoomed = zoomed;
            return false;
        }

        if (rect == polledFgRect && zoomed == polledFgZoomed)
            return false;

        polledFgRect = rect;
        polledFgZoomed = zoomed;

        IReadOnlyList<MonitorState> monitors;
        try { monitors = windowSystem.GetMonitors(); }
        catch { return false; }
        if (monitors.Count == 0) return false;

        WindowInspectInfo? window = windowSystem.InspectWindow(hwnd, monitors, fastSkipIneligible: true);
        if (window is null) return false;

        // Sync Layer 1 validRectCache using the same single InspectWindow result (zero duplicate inspect).
        onPolledWindowChanged?.Invoke(window, monitors);
        OnWindowLocationChanged(window, monitors, fromMoveSizeEnd: false);
        return true;
    }

    /// <summary>Commits any staged moves whose quiet window has elapsed. NEVER enumerates monitors/windows before any entry is due.</summary>
    public int ProcessStagedCommits()
    {
        if (disposed) return 0;
        DateTimeOffset now = clock();
        if (isDisplayOffOrLocked)
        {
            stagedSnapshot.Clear();
            stageCommitTimer?.Stop();
            return 0;
        }
        if (now < captureFrozenUntil)
        {
            foreach (nint nonDrag in stagedSnapshot.Where(kv => !kv.Value.FromMoveSizeEnd).Select(kv => kv.Key).ToArray())
                stagedSnapshot.Remove(nonDrag);
            RescheduleStageCommitTimer(now);
            return 0;
        }
        if (!CanAutoUpdateBaseline(now) || stagedSnapshot.Count == 0)
        {
            if (stagedSnapshot.Count == 0) stageCommitTimer?.Stop();
            return 0;
        }

        // CRITICAL: check due BEFORE touching GetMonitors() or EnumerateTopLevelWindows()!
        var due = stagedSnapshot.Values.Where(item => now >= item.CommitAt).ToList();
        if (due.Count == 0)
        {
            RescheduleStageCommitTimer(now);
            return 0;
        }

        IReadOnlyList<MonitorState> monitors;
        IReadOnlyList<WindowInspectInfo> allWindows;
        try
        {
            monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0)
            {
                RescheduleStageCommitTimer(now);
                return 0;
            }
            allWindows = windowSystem.EnumerateTopLevelWindows();
        }
        catch
        {
            RescheduleStageCommitTimer(now);
            return 0;
        }

        string liveTopoKey = LayoutStore.TopologyKey(monitors);
        WindowRescueSettings rescueSettings = getRescueSettings();
        var allTrackable = allWindows
            .Where(w => WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out _))
            .ToList();

        int committed = 0;
        foreach (StagedWindowMove item in due)
        {
            stagedSnapshot.Remove(item.Handle);
            if (!StringComparer.Ordinal.Equals(item.TopologyKey, liveTopoKey)) continue;

            WindowInspectInfo? live = allTrackable.FirstOrDefault(w => w.Handle == item.Handle)
                ?? windowSystem.InspectWindow(item.Handle, monitors, fastSkipIneligible: false);
            if (live is null) continue;
            if (!WindowPositionEvaluator.IsPositionTrackable(live, rescueSettings, monitors, out _)) continue;
            if (!live.IsIconic && WindowRescueEvaluator.EvaluateAnomaly(live, rescueSettings, monitors, out _) != WindowAnomalyKind.None) continue;

            if (UpsertBaselineEntry(liveTopoKey, monitors, live, allTrackable, now, onlyIfUntracked: item.OnlyIfUntracked))
                committed++;
        }

        RescheduleStageCommitTimer(now);

        if (committed > 0)
        {
            MarkDirtyAndSchedulePersist();
            // Reuse (monitors, allWindows) instead of re-enumerating the desktop a second time.
            ScanDriftWithSnapshot(monitors, allWindows, stageUntracked: false, notify: true);
        }
        return committed;
    }

    public IReadOnlyList<WindowDriftEvaluation> ScanDrift(bool stageUntracked = false, bool notify = true)
    {
        IReadOnlyList<MonitorState> monitors;
        IReadOnlyList<WindowInspectInfo> windows;
        try
        {
            monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0) return lastEvaluations;
            windows = windowSystem.EnumerateTopLevelWindows();
        }
        catch (Exception ex)
        {
            store.AppendActivityLog("[窗口防漂移扫描异常] " + ex.Message);
            return lastEvaluations;
        }

        return ScanDriftWithSnapshot(monitors, windows, stageUntracked, notify);
    }

    /// <summary>Evaluates drift using an already-enumerated (monitors, windows) snapshot (zero duplicate Win32 enumeration).</summary>
    internal IReadOnlyList<WindowDriftEvaluation> ScanDriftWithSnapshot(
        IReadOnlyList<MonitorState> monitors,
        IReadOnlyList<WindowInspectInfo> windows,
        bool stageUntracked = false,
        bool notify = true)
    {
        if (monitors.Count == 0) return lastEvaluations;

        lastMonitors = monitors.ToList();
        currentTopologyKey = LayoutStore.TopologyKey(monitors);
        WindowRescueSettings rescueSettings = getRescueSettings();

        var trackable = new List<WindowInspectInfo>(windows.Count);
        var evals = new List<WindowDriftEvaluation>(windows.Count);

        foreach (WindowInspectInfo w in windows)
        {
            if (WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out string? excl))
                trackable.Add(w);
            else
                evals.Add(new WindowDriftEvaluation(w, null, WindowDriftStatus.Excluded, 0, 0, 0, 0, false, null, false, false, excl ?? "已排除"));
        }

        TopologyBaseline? baseline = document.TopologyBaselines.GetValueOrDefault(currentTopologyKey);
        var matched = baseline is not null
            ? WindowPositionEvaluator.MatchWindows(trackable, baseline.Windows)
            : new Dictionary<nint, WindowPositionEntry>();

        DateTimeOffset now = clock();
        bool stagedAny = false;
        foreach (WindowInspectInfo w in trackable)
        {
            matched.TryGetValue(w.Handle, out WindowPositionEntry? entry);
            var eval = WindowPositionEvaluator.EvaluateDrift(w, entry, guardSettings, rescueSettings, monitors);
            evals.Add(eval);

            if (stageUntracked && eval.Status == WindowDriftStatus.Untracked && CanAutoUpdateBaseline(now)
                && !w.IsIconic && !stagedSnapshot.ContainsKey(w.Handle)
                && !(programmaticIgnoreUntil.TryGetValue(w.Handle, out DateTimeOffset ign) && now < ign))
            {
                stagedSnapshot[w.Handle] = new StagedWindowMove(w.Handle, w, currentTopologyKey, FromMoveSizeEnd: false, now + LocationChangeDelay, OnlyIfUntracked: true);
                stagedAny = true;
            }
        }
        if (stagedAny) RescheduleStageCommitTimer(now);

        PruneStalePerHandleState(windows, now);

        lastEvaluations = evals
            .OrderBy(e => e.Status switch
            {
                WindowDriftStatus.Drifted => 0,
                WindowDriftStatus.Layer1Anomaly => 1,
                WindowDriftStatus.Aligned => 2,
                WindowDriftStatus.Untracked => 3,
                _ => 4
            })
            .ThenBy(e => e.Window.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Window.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (notify) RaiseStateChanged();
        return lastEvaluations;
    }

    /// <summary>Looks up a saved Layer 2 baseline rect so Layer 1 anomaly rescue can land straight on the remembered slot in one move.</summary>
    internal WinRect? TryGetBaselineRect(WindowInspectInfo window, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0) return null;
        string topoKey = LayoutStore.TopologyKey(monitors);
        if (!document.TopologyBaselines.TryGetValue(topoKey, out TopologyBaseline? baseline) || baseline.Windows.Count == 0)
            return null;

        WindowRescueSettings rescueSettings = getRescueSettings();
        WindowPositionEntry? entry = MatchSingleAgainstBaseline(window, monitors, rescueSettings, baseline.Windows);
        if (entry is null) return null;

        WinRect raw = entry.NormalRect.IsEmpty ? entry.WindowRect : entry.NormalRect;
        if (raw.IsEmpty || raw.Left <= -10000 || raw.Top <= -10000) return null;
        return WindowPositionEvaluator.ClampRectToActiveMonitors(raw, monitors);
    }

    public int CaptureCurrentBaseline(string trigger = "手动记录基线")
    {
        var monitors = windowSystem.GetMonitors();
        if (monitors.Count == 0)
            throw new InvalidOperationException("未检测到活动显示器，无法记录窗口位置。");
        var windows = windowSystem.EnumerateTopLevelWindows();
        WindowRescueSettings rescueSettings = getRescueSettings();
        DateTimeOffset now = clock();

        string topoKey = LayoutStore.TopologyKey(monitors);
        var entries = CaptureEntries(windows, rescueSettings, monitors, now);

        document.TopologyBaselines[topoKey] = new TopologyBaseline
        {
            TopologyKey = topoKey,
            UpdatedAt = now,
            Monitors = monitors.ToList(),
            Windows = entries
        };
        TrimBaselines();
        stagedSnapshot.Clear();
        stageCommitTimer?.Stop();
        autoRestoreCountThisRound.Clear();
        PersistDocumentNow();
        ScanDriftWithSnapshot(monitors, windows, stageUntracked: false, notify: true);

        string msg = $"已记录当前 {monitors.Count} 屏基线：共记忆 {entries.Count} 个窗口位置与大小。";
        store.AppendActivityLog($"[窗口防漂移] {trigger} | 拓扑 {topoKey[..8]} | 记忆 {entries.Count} 窗");
        StatusMessage?.Invoke(msg);
        return entries.Count;
    }

    public bool UpdateSingleWindowBaseline(nint handle)
    {
        var monitors = windowSystem.GetMonitors();
        if (monitors.Count == 0) throw new InvalidOperationException("未检测到活动显示器。");
        WindowInspectInfo? live = windowSystem.InspectWindow(handle, monitors, fastSkipIneligible: false);
        if (live is null) throw new InvalidOperationException("目标窗口已关闭。");
        WindowRescueSettings rescueSettings = getRescueSettings();
        if (!WindowPositionEvaluator.IsPositionTrackable(live, rescueSettings, monitors, out string? excl))
            throw new InvalidOperationException($"该窗口不在追踪范围内：{excl}");
        if (!live.IsIconic && WindowRescueEvaluator.EvaluateAnomaly(live, rescueSettings, monitors, out string l1) != WindowAnomalyKind.None)
            throw new InvalidOperationException($"该窗口仍处于异常状态（{l1}），请先执行异常召回。");

        string topoKey = LayoutStore.TopologyKey(monitors);
        var allWindows = windowSystem.EnumerateTopLevelWindows();
        var allTrackable = BuildTrackableList(allWindows, monitors, rescueSettings, live);
        UpsertBaselineEntry(topoKey, monitors, live, allTrackable, clock());
        stagedSnapshot.Remove(handle);
        RescheduleStageCommitTimer(clock());
        PersistDocumentNow();
        ScanDriftWithSnapshot(monitors, allWindows, stageUntracked: false, notify: true);
        StatusMessage?.Invoke($"已更新“{live.ProcessName}”在当前屏幕组合的记忆基线。");
        return true;
    }

    public WindowRescueAttempt RestoreSingleWindow(nint handle, string trigger, bool userInitiated)
    {
        if (restoring)
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedCooldown, default, 0, "正在执行批量归位，请稍候。");

        restoring = true;
        beginHistoryBatch?.Invoke();
        try
        {
            var monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0)
                return new WindowRescueAttempt(WindowRescueOutcome.Failed, default, 0, "未检测到活动显示器。");

            WindowInspectInfo? live = windowSystem.InspectWindow(handle, monitors, fastSkipIneligible: false);
            if (live is null)
                return new WindowRescueAttempt(WindowRescueOutcome.WindowClosed, default, 0, "目标窗口已关闭。");

            string topoKey = LayoutStore.TopologyKey(monitors);
            if (!document.TopologyBaselines.TryGetValue(topoKey, out TopologyBaseline? baseline))
                return new WindowRescueAttempt(WindowRescueOutcome.SkippedExcluded, live.WindowRect, 0, "当前屏幕组合尚未记录基线。");

            WindowRescueSettings rescueSettings = getRescueSettings();
            WindowPositionEntry? entry = MatchSingleAgainstBaseline(live, monitors, rescueSettings, baseline.Windows);
            var eval = WindowPositionEvaluator.EvaluateDrift(live, entry, guardSettings, rescueSettings, monitors);
            if (eval.Status != WindowDriftStatus.Drifted || eval.TargetRect is null)
                return new WindowRescueAttempt(WindowRescueOutcome.SkippedNormal, live.WindowRect, 0, eval.Reason);

            bool silentGame = rescueSettings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);
            var undoItems = new List<WindowUndoItem>(1);
            var attempt = ExecuteRestoreEvaluation(
                eval, trigger, userInitiated, silentGame, monitors, undoItems,
                activateWindow: userInitiated && !silentGame && !eval.PreserveMinimized);
            if (undoItems.Count > 0)
            {
                RecordUndoBatch(new WindowUndoBatch(clock(), trigger, undoItems), userInitiated);
                if (userInitiated) autoRestoreCountThisRound.Remove(handle);
            }

            ScanDrift(stageUntracked: false, notify: true);
            return attempt;
        }
        finally
        {
            endHistoryBatch?.Invoke();
            restoring = false;
        }
    }

    public WindowPositionBatchSummary RestoreDriftedWindows(string trigger, bool userInitiated, IReadOnlySet<nint>? skipHandles = null)
    {
        if (restoring)
            return new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, false);

        restoring = true;
        beginHistoryBatch?.Invoke();
        try
        {
            if (userInitiated) autoRestoreCountThisRound.Clear();
            var evaluated = ScanDrift(stageUntracked: false, notify: false);
            var drifted = evaluated
                .Where(e => e.Status == WindowDriftStatus.Drifted
                    && e.TargetRect is not null
                    && (skipHandles is null || !skipHandles.Contains(e.Window.Handle)))
                .ToList();
            if (drifted.Count == 0)
            {
                if (userInitiated) StatusMessage?.Invoke("扫描完成：所有已记忆窗口均已对齐，无需归位。");
                RaiseStateChanged();
                return new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, false);
            }

            var monitors = windowSystem.GetMonitors();
            WindowRescueSettings rescueSettings = getRescueSettings();
            bool silentGame = rescueSettings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);

            int restoredCount = 0, skippedGame = 0, accessDenied = 0, skippedCooldown = 0, failed = 0;
            var undoItems = new List<WindowUndoItem>(drifted.Count);

            foreach (WindowDriftEvaluation eval in drifted)
            {
                bool allowActivate = userInitiated && !silentGame && eval.TargetMaximized && !eval.PreserveMinimized;
                var attempt = ExecuteRestoreEvaluation(eval, trigger, userInitiated, silentGame, monitors, undoItems, activateWindow: allowActivate);
                switch (attempt.Outcome)
                {
                    case WindowRescueOutcome.Rescued: restoredCount++; break;
                    case WindowRescueOutcome.SkippedGameMode: skippedGame++; break;
                    case WindowRescueOutcome.AccessDeniedUipi: accessDenied++; break;
                    case WindowRescueOutcome.SkippedCooldown: skippedCooldown++; break;
                    case WindowRescueOutcome.Failed:
                    case WindowRescueOutcome.VerificationFailed:
                    case WindowRescueOutcome.HungWindow:
                        failed++;
                        break;
                }
            }

            if (undoItems.Count > 0)
                RecordUndoBatch(new WindowUndoBatch(clock(), trigger, undoItems), userInitiated);

            ScanDrift(stageUntracked: false, notify: true);
            if (userInitiated)
            {
                string msg = $"窗口归位完成：成功 {restoredCount}/{drifted.Count}" +
                    (accessDenied > 0 ? $"，管理员窗口受限 {accessDenied}" : "") +
                    (skippedGame > 0 ? $"，游戏保护跳过 {skippedGame}" : "") +
                    (failed > 0 ? $"，未完成 {failed}" : "") + "。";
                StatusMessage?.Invoke(msg);
            }
            return new WindowPositionBatchSummary(drifted.Count, restoredCount, skippedGame, accessDenied, skippedCooldown, failed, silentGame);
        }
        finally
        {
            endHistoryBatch?.Invoke();
            restoring = false;
        }
    }

    public WindowPositionPreset SaveCurrentAsPreset(string name)
    {
        string normalized = WindowPositionEvaluator.NormalizePresetName(name);
        if (document.Presets.Count >= WindowPositionsDocument.MaxPresets)
            throw new InvalidOperationException($"命名预设已达到 {WindowPositionsDocument.MaxPresets} 个上限，请先删除旧预设。");
        if (document.Presets.Any(p => StringComparer.OrdinalIgnoreCase.Equals(p.Name, normalized)))
            throw new InvalidOperationException($"已存在同名预设“{normalized}”，请换一个名称。");

        var monitors = windowSystem.GetMonitors();
        if (monitors.Count == 0)
            throw new InvalidOperationException("未检测到活动显示器，无法保存预设。");
        var windows = windowSystem.EnumerateTopLevelWindows();
        DateTimeOffset now = clock();
        var entries = CaptureEntries(windows, getRescueSettings(), monitors, now);
        if (entries.Count == 0)
            throw new InvalidOperationException("当前没有可记录的普通窗口。");

        var preset = new WindowPositionPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = normalized,
            TopologyKey = LayoutStore.TopologyKey(monitors),
            CreatedAt = now,
            UpdatedAt = now,
            Monitors = monitors.ToList(),
            Windows = entries
        };
        document.Presets.Insert(0, preset);
        PersistDocumentNow();
        RaiseStateChanged();
        StatusMessage?.Invoke($"已保存窗口布局预设“{preset.Name}”（共 {entries.Count} 个窗口）。");
        return preset;
    }

    public WindowPositionBatchSummary RestorePreset(string presetId, bool userInitiated = true)
    {
        WindowPositionPreset preset = document.Presets.FirstOrDefault(p => p.Id == presetId)
            ?? throw new InvalidOperationException("未找到指定的窗口布局预设。");
        if (restoring)
            return new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, false);

        restoring = true;
        beginHistoryBatch?.Invoke();
        try
        {
            var monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0) throw new InvalidOperationException("未检测到活动显示器。");
            var windows = windowSystem.EnumerateTopLevelWindows();
            WindowRescueSettings rescueSettings = getRescueSettings();
            bool silentGame = rescueSettings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);

            var trackable = windows.Where(w => WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out _)).ToList();
            var matched = WindowPositionEvaluator.MatchWindows(trackable, preset.Windows);

            int matchedNeedMove = 0, restoredCount = 0, skippedGame = 0, accessDenied = 0, skippedCooldown = 0, failed = 0;
            var undoItems = new List<WindowUndoItem>();

            foreach (WindowInspectInfo live in trackable)
            {
                if (!matched.TryGetValue(live.Handle, out WindowPositionEntry? entry)) continue;
                var eval = WindowPositionEvaluator.EvaluateDrift(live, entry, guardSettings, rescueSettings, monitors);
                if (eval.Status != WindowDriftStatus.Drifted || eval.TargetRect is null) continue;

                matchedNeedMove++;
                bool allowActivate = userInitiated && !silentGame && eval.TargetMaximized && !eval.PreserveMinimized;
                var attempt = ExecuteRestoreEvaluation(eval, $"预设：{preset.Name}", userInitiated, silentGame, monitors, undoItems, activateWindow: allowActivate);
                switch (attempt.Outcome)
                {
                    case WindowRescueOutcome.Rescued: restoredCount++; break;
                    case WindowRescueOutcome.SkippedGameMode: skippedGame++; break;
                    case WindowRescueOutcome.AccessDeniedUipi: accessDenied++; break;
                    case WindowRescueOutcome.SkippedCooldown: skippedCooldown++; break;
                    case WindowRescueOutcome.Failed:
                    case WindowRescueOutcome.VerificationFailed:
                    case WindowRescueOutcome.HungWindow:
                        failed++;
                        break;
                }
            }

            if (undoItems.Count > 0)
                RecordUndoBatch(new WindowUndoBatch(clock(), $"预设：{preset.Name}", undoItems), userInitiated);

            ScanDrift(stageUntracked: false, notify: true);
            StatusMessage?.Invoke($"已应用预设“{preset.Name}”：归位 {restoredCount}/{matchedNeedMove} 个窗口。");
            return new WindowPositionBatchSummary(matchedNeedMove, restoredCount, skippedGame, accessDenied, skippedCooldown, failed, silentGame);
        }
        finally
        {
            endHistoryBatch?.Invoke();
            restoring = false;
        }
    }

    public void RenamePreset(string presetId, string newName)
    {
        string normalized = WindowPositionEvaluator.NormalizePresetName(newName);
        WindowPositionPreset preset = document.Presets.FirstOrDefault(p => p.Id == presetId)
            ?? throw new InvalidOperationException("未找到指定的窗口布局预设。");
        if (document.Presets.Any(p => p.Id != presetId && StringComparer.OrdinalIgnoreCase.Equals(p.Name, normalized)))
            throw new InvalidOperationException($"已存在同名预设“{normalized}”。");

        preset.Name = normalized;
        preset.UpdatedAt = clock();
        PersistDocumentNow();
        RaiseStateChanged();
        StatusMessage?.Invoke($"已将预设重命名为“{normalized}”。");
    }

    public void DeletePreset(string presetId)
    {
        int removed = document.Presets.RemoveAll(p => p.Id == presetId);
        if (removed == 0) return;
        PersistDocumentNow();
        RaiseStateChanged();
        StatusMessage?.Invoke("已删除窗口布局预设。");
    }

    public WindowPositionBatchSummary UndoLastRestore()
    {
        WindowUndoBatch? batch;
        if (lastManualUndoBatch is { Items.Count: > 0 })
        {
            batch = lastManualUndoBatch;
            lastManualUndoBatch = null;
        }
        else if (lastAutoUndoBatch is { Items.Count: > 0 })
        {
            batch = lastAutoUndoBatch;
            lastAutoUndoBatch = null;
        }
        else
        {
            return new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, false);
        }

        if (restoring)
            return new WindowPositionBatchSummary(0, 0, 0, 0, 0, 0, false);

        onUndoStopSweepTimers?.Invoke();

        restoring = true;
        beginHistoryBatch?.Invoke();
        try
        {
            var monitors = windowSystem.GetMonitors();
            WindowRescueSettings rescueSettings = getRescueSettings();
            bool silentGame = rescueSettings.GameModeSilentProtection && windowSystem.IsForegroundFullscreenGame(monitors);
            DateTimeOffset now = clock();

            int restoredCount = 0, skippedGame = 0, accessDenied = 0, skippedIdentity = 0, failed = 0;
            foreach (WindowUndoItem item in batch.Items)
            {
                WindowInspectInfo? live = windowSystem.InspectWindow(item.Handle, monitors, fastSkipIneligible: false);
                if (live is null) continue;

                if (live.ProcessId != item.ProcessId
                    || !StringComparer.OrdinalIgnoreCase.Equals(live.ClassName?.Trim(), item.ClassName?.Trim()))
                {
                    skippedIdentity++;
                    store.AppendActivityLog($"[窗口防漂移] 撤回跳过（句柄已复用或身份变更）| 预期 {item.ProcessName}({item.ProcessId}/{item.ClassName})，实际 {live.ProcessName}({live.ProcessId}/{live.ClassName})");
                    continue;
                }

                WinRect target;
                if (item.BeforeMaximized && !item.BeforeMinimized && !item.BeforeWindowRect.IsEmpty && monitors.Count > 0)
                {
                    MonitorState beforeMon = WindowRescueEvaluator.FindPlacementMonitor(item.BeforeWindowRect, monitors);
                    target = WindowPositionEvaluator.ClampRectToMonitor(item.BeforeRect, beforeMon);
                }
                else
                {
                    target = WindowPositionEvaluator.ClampRectToActiveMonitors(item.BeforeRect, monitors);
                }

                if (item.BeforeMaximized && !item.BeforeMinimized && silentGame)
                {
                    skippedGame++;
                    continue;
                }

                WinRect beforeUndoRect = live.IsIconic ? live.NormalRect : live.WindowRect;
                bool targetMax = item.BeforeMinimized ? item.BeforeRestoreToMaximized : item.BeforeMaximized;
                bool allowActivate = !item.BeforeMinimized && item.BeforeMaximized && !silentGame;

                programmaticIgnoreUntil[live.Handle] = now + TimeSpan.FromSeconds(3);
                var attempt = windowSystem.RestoreWindowPlacement(
                    live, target, targetMax, item.BeforeMinimized, activate: allowActivate, monitors);

                stagedSnapshot.Remove(live.Handle);
                userPinnedUntil[live.Handle] = now + TimeSpan.FromSeconds(15);
                cooldownUntil[live.Handle] = (now + TimeSpan.FromSeconds(15), WindowRescueOutcome.Rescued);

                switch (attempt.Outcome)
                {
                    case WindowRescueOutcome.Rescued: restoredCount++; break;
                    case WindowRescueOutcome.AccessDeniedUipi: accessDenied++; break;
                    default: failed++; break;
                }

                var rec = new WindowRescueRecord(
                    now, $"撤回（{batch.SourceName}）", item.ProcessName, item.ClassName ?? "", item.Title,
                    WindowAnomalyKind.PositionDrifted, beforeUndoRect, attempt.AfterRect, attempt.Outcome, attempt.Details);
                recordSharedHistory(rec);
                store.AppendActivityLog($"[窗口防漂移] 撤回({batch.SourceName}) | {item.ProcessName} | {beforeUndoRect.FormatCompact()} -> {attempt.AfterRect.FormatCompact()} | {attempt.Outcome}");
            }

            RescheduleStageCommitTimer(now);
            ScanDrift(stageUntracked: false, notify: true);
            string msg = $"已撤回“{batch.SourceName}”：恢复 {restoredCount}/{batch.Items.Count} 个窗口" +
                (skippedIdentity > 0 ? $"（跳过 {skippedIdentity} 个句柄已复用窗口）" : "") + "。";
            StatusMessage?.Invoke(msg);
            return new WindowPositionBatchSummary(batch.Items.Count, restoredCount, skippedGame, accessDenied, skippedIdentity, failed, silentGame);
        }
        finally
        {
            endHistoryBatch?.Invoke();
            restoring = false;
        }
    }

    internal void SeedPreviewState(TopologyBaseline baseline, IEnumerable<WindowPositionPreset> presets, WindowUndoBatch? undoBatch = null)
    {
        document = new WindowPositionsDocument();
        document.TopologyBaselines[baseline.TopologyKey] = baseline;
        document.Presets.AddRange(presets);
        lastAutoUndoBatch = undoBatch;
        lastManualUndoBatch = null;
        ScanDrift(stageUntracked: false, notify: true);
    }

    internal void FlushPendingPersist()
    {
        if (dirty) PersistDocumentNow();
        if (enableTimers) store.FlushAsyncWrites(TimeSpan.FromMilliseconds(1000));
    }

    private bool CanAcceptLocationEventPreInspect(nint hwnd, bool fromMoveSizeEnd, DateTimeOffset now)
    {
        if (programmaticIgnoreUntil.TryGetValue(hwnd, out DateTimeOffset ignUntil) && now < ignUntil)
        {
            if (!fromMoveSizeEnd) return false;
            programmaticIgnoreUntil.Remove(hwnd);
        }

        if (!guardSettings.Enabled || !guardSettings.AutoTrackUserMoves || guardSettings.LockBaseline || isDisplayOffOrLocked)
            return false;

        if (now < captureFrozenUntil && !fromMoveSizeEnd)
            return false;

        return true;
    }

    private WindowPositionEntry? FindPass1BaselineEntry(string topoKey, WindowInspectInfo window) =>
        document.TopologyBaselines.TryGetValue(topoKey, out TopologyBaseline? baseline)
            ? FindPass1InEntries(baseline.Windows, window)
            : null;

    private static WindowPositionEntry? FindPass1InEntries(IReadOnlyList<WindowPositionEntry> entries, WindowInspectInfo window)
    {
        if (window.Handle == IntPtr.Zero) return null;
        string? cls = window.ClassName?.Trim();
        for (int i = 0; i < entries.Count; i++)
        {
            WindowPositionEntry e = entries[i];
            if (e.LastHandle != 0
                && e.Handle == window.Handle
                && e.ProcessId == window.ProcessId
                && StringComparer.OrdinalIgnoreCase.Equals(e.ClassName?.Trim(), cls))
            {
                return e;
            }
        }
        return null;
    }

    private static bool MatchesBaselineExactly(WindowInspectInfo window, WindowPositionEntry entry)
    {
        bool minimized = window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized;
        bool maximized = window.IsZoomed || window.ShowCmd == WindowRescueEvaluator.SwShowMaximized || (minimized && window.RestoreToMaximized);
        if (entry.IsMinimized != minimized || entry.IsMaximized != maximized)
            return false;
        WinRect refNormal = minimized || window.IsZoomed ? window.NormalRect : window.WindowRect;
        if (refNormal.IsEmpty) refNormal = window.WindowRect;
        return entry.WindowRect == window.WindowRect && entry.NormalRect == refNormal;
    }

    private void RescheduleStageCommitTimer(DateTimeOffset now)
    {
        if (stageCommitTimer is null || disposed) return;
        if (stagedSnapshot.Count == 0 || isDisplayOffOrLocked)
        {
            stageCommitTimer.Stop();
            return;
        }

        DateTimeOffset earliest = DateTimeOffset.MaxValue;
        foreach (StagedWindowMove item in stagedSnapshot.Values)
        {
            if (item.CommitAt < earliest) earliest = item.CommitAt;
        }
        if (now < captureFrozenUntil && earliest < captureFrozenUntil)
            earliest = captureFrozenUntil + TimeSpan.FromMilliseconds(50);

        int delayMs = (int)Math.Clamp((earliest - now).TotalMilliseconds, 100, 60_000);
        stageCommitTimer.Stop();
        stageCommitTimer.Interval = delayMs;
        stageCommitTimer.Start();
    }

    private void UpdateForegroundWatchTimerState()
    {
        if (foregroundWatchTimer is null || disposed) return;
        bool shouldRun = guardSettings.Enabled && guardSettings.AutoTrackUserMoves && !guardSettings.LockBaseline && !isDisplayOffOrLocked;
        if (shouldRun && !foregroundWatchTimer.Enabled) foregroundWatchTimer.Start();
        else if (!shouldRun && foregroundWatchTimer.Enabled) foregroundWatchTimer.Stop();
    }

    private void ResetPolledForeground()
    {
        polledFgHandle = IntPtr.Zero;
        polledFgRect = default;
        polledFgZoomed = false;
    }

    private void RecordUndoBatch(WindowUndoBatch batch, bool userInitiated)
    {
        if (userInitiated) lastManualUndoBatch = batch;
        else lastAutoUndoBatch = batch;
    }

    private void FlushValidStagedBeforeLock(DateTimeOffset now)
    {
        IReadOnlyList<MonitorState> monitors;
        IReadOnlyList<WindowInspectInfo> allWindows;
        try
        {
            monitors = windowSystem.GetMonitors();
            if (monitors.Count == 0) return;
            allWindows = windowSystem.EnumerateTopLevelWindows();
        }
        catch { return; }

        string liveTopoKey = LayoutStore.TopologyKey(monitors);
        WindowRescueSettings rescueSettings = getRescueSettings();
        var allTrackable = allWindows
            .Where(w => WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out _))
            .ToList();

        int committed = 0;
        foreach (StagedWindowMove item in stagedSnapshot.Values.ToList())
        {
            if (!StringComparer.Ordinal.Equals(item.TopologyKey, liveTopoKey)) continue;
            WindowInspectInfo? live = allTrackable.FirstOrDefault(w => w.Handle == item.Handle)
                ?? windowSystem.InspectWindow(item.Handle, monitors, fastSkipIneligible: false);
            if (live is null) continue;
            if (!WindowPositionEvaluator.IsPositionTrackable(live, rescueSettings, monitors, out _)) continue;
            if (!live.IsIconic && WindowRescueEvaluator.EvaluateAnomaly(live, rescueSettings, monitors, out _) != WindowAnomalyKind.None) continue;

            if (UpsertBaselineEntry(liveTopoKey, monitors, live, allTrackable, now, onlyIfUntracked: item.OnlyIfUntracked))
                committed++;
        }

        if (committed > 0)
            PersistDocumentNow();
    }

    private WindowRescueAttempt ExecuteRestoreEvaluation(
        WindowDriftEvaluation eval,
        string trigger,
        bool userInitiated,
        bool silentGame,
        IReadOnlyList<MonitorState> monitors,
        List<WindowUndoItem> undoItems,
        bool activateWindow)
    {
        WindowInspectInfo window = eval.Window;
        DateTimeOffset now = clock();

        if (!userInitiated)
        {
            if (userPinnedUntil.TryGetValue(window.Handle, out DateTimeOffset pinUntil) && now < pinUntil)
                return new WindowRescueAttempt(WindowRescueOutcome.SkippedCooldown, window.WindowRect, 0, "用户刚刚手动调整该窗口，本轮巡检已跳过不拉回。");

            if (autoRestoreCountThisRound.TryGetValue(window.Handle, out int cnt) && cnt >= MaxAutoRestoresPerRound)
                return new WindowRescueAttempt(WindowRescueOutcome.SkippedCooldown, window.WindowRect, 0, "本轮唤醒已达到单窗自动归位次数上限，已跳过防拉扯。");

            if (cooldownUntil.TryGetValue(window.Handle, out var cd) && now < cd.Until)
                return new WindowRescueAttempt(WindowRescueOutcome.SkippedCooldown, window.WindowRect, 0, "窗口处于防漂移冷却期，已跳过。");
        }

        bool requiresMaximizeTransition = !eval.PreserveMinimized && (eval.MaximizedMismatch || eval.TargetMaximized);
        if (requiresMaximizeTransition && silentGame)
        {
            var gameRec = new WindowRescueRecord(
                now, trigger, FormatProc(window), window.ClassName, FormatTitle(window),
                WindowAnomalyKind.PositionDrifted, window.WindowRect, window.WindowRect,
                WindowRescueOutcome.SkippedGameMode, "前台全屏游戏保护：已跳过最大化/还原切换以避免闪烁或抢焦点。");
            recordSharedHistory(gameRec);
            return new WindowRescueAttempt(WindowRescueOutcome.SkippedGameMode, window.WindowRect, 0, gameRec.Details);
        }

        bool beforeMin = window.IsIconic || window.ShowCmd == WindowRescueEvaluator.SwShowMinimized;
        bool beforeMax = window.IsZoomed || window.ShowCmd == WindowRescueEvaluator.SwShowMaximized;
        bool beforeFixed = ((long)window.Style & WindowRescueEvaluator.WsThickFrame) == 0;
        WinRect beforeRect = beforeMin || beforeMax ? window.NormalRect : window.WindowRect;
        if (beforeRect.IsEmpty) beforeRect = window.WindowRect;

        programmaticIgnoreUntil[window.Handle] = now + TimeSpan.FromSeconds(3);
        WindowRescueAttempt attempt = windowSystem.RestoreWindowPlacement(
            window, eval.TargetRect!.Value, eval.TargetMaximized, eval.PreserveMinimized,
            activate: activateWindow, monitors);

        stagedSnapshot.Remove(window.Handle);
        TimeSpan cdSpan = attempt.Outcome switch
        {
            WindowRescueOutcome.AccessDeniedUipi => AccessDeniedCooldown,
            WindowRescueOutcome.HungWindow => HungCooldown,
            _ => RestoreCooldown
        };
        cooldownUntil[window.Handle] = (now + cdSpan, attempt.Outcome);

        if (attempt.Outcome == WindowRescueOutcome.Rescued)
        {
            if (!userInitiated)
                autoRestoreCountThisRound[window.Handle] = autoRestoreCountThisRound.GetValueOrDefault(window.Handle) + 1;

            undoItems.Add(new WindowUndoItem(
                window.Handle, window.ProcessId, FormatProc(window), window.ClassName, FormatTitle(window),
                beforeRect, beforeMax, beforeMin, beforeFixed,
                BeforeWindowRect: window.WindowRect,
                BeforeRestoreToMaximized: window.RestoreToMaximized));
        }

        var record = new WindowRescueRecord(
            Timestamp: now,
            Trigger: trigger,
            ProcessName: FormatProc(window),
            ClassName: window.ClassName,
            Title: FormatTitle(window),
            Anomaly: WindowAnomalyKind.PositionDrifted,
            BeforeRect: beforeMin ? window.NormalRect : window.WindowRect,
            AfterRect: attempt.AfterRect,
            Outcome: attempt.Outcome,
            Details: attempt.Details);
        recordSharedHistory(record);

        if (attempt.Outcome == WindowRescueOutcome.Rescued)
        {
            store.AppendActivityLog($"[窗口防漂移] {trigger} | {record.ProcessName} ({record.Title}) | {record.BeforeRect.FormatCompact()} -> {record.AfterRect.FormatCompact()}");
        }
        else if (attempt.Outcome is WindowRescueOutcome.AccessDeniedUipi or WindowRescueOutcome.HungWindow or WindowRescueOutcome.Failed or WindowRescueOutcome.VerificationFailed)
        {
            store.AppendActivityLog($"[窗口防漂移未完成] {trigger} | {record.ProcessName} ({record.Title}) | {attempt.Outcome} | {attempt.Details}");
        }

        return attempt;
    }

    private bool CanAutoUpdateBaseline(DateTimeOffset now) =>
        guardSettings.Enabled
        && guardSettings.AutoTrackUserMoves
        && !guardSettings.LockBaseline
        && !isDisplayOffOrLocked
        && now >= captureFrozenUntil;

    private static List<WindowInspectInfo> BuildTrackableList(
        IReadOnlyList<WindowInspectInfo> windows,
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings rescueSettings,
        WindowInspectInfo? ensureIncluded = null)
    {
        var list = new List<WindowInspectInfo>(windows.Count);
        bool found = false;
        foreach (WindowInspectInfo w in windows)
        {
            if (ensureIncluded is not null && w.Handle == ensureIncluded.Handle)
            {
                list.Add(ensureIncluded);
                found = true;
            }
            else if (WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out _))
            {
                list.Add(w);
            }
        }
        if (ensureIncluded is not null && !found)
            list.Add(ensureIncluded);
        return list;
    }

    private List<WindowInspectInfo> EnumerateTrackableWindows(
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings rescueSettings,
        WindowInspectInfo? ensureIncluded = null)
    {
        try
        {
            return BuildTrackableList(windowSystem.EnumerateTopLevelWindows(), monitors, rescueSettings, ensureIncluded);
        }
        catch
        {
            return ensureIncluded is not null ? [ensureIncluded] : [];
        }
    }

    private WindowPositionEntry? MatchSingleAgainstBaseline(
        WindowInspectInfo target,
        IReadOnlyList<MonitorState> monitors,
        WindowRescueSettings rescueSettings,
        IReadOnlyList<WindowPositionEntry> entries)
    {
        var allTrackable = EnumerateTrackableWindows(monitors, rescueSettings, target);
        var matched = WindowPositionEvaluator.MatchWindows(allTrackable, entries);
        return matched.TryGetValue(target.Handle, out WindowPositionEntry? entry) ? entry : null;
    }

    private void PruneStalePerHandleState(IReadOnlyList<WindowInspectInfo> windows, DateTimeOffset now)
    {
        var aliveHandles = new HashSet<nint>(windows.Select(w => w.Handle));
        foreach (nint key in cooldownUntil.Where(p => !aliveHandles.Contains(p.Key) || now >= p.Value.Until).Select(p => p.Key).ToArray())
            cooldownUntil.Remove(key);
        foreach (nint key in userPinnedUntil.Where(p => !aliveHandles.Contains(p.Key) || now >= p.Value).Select(p => p.Key).ToArray())
            userPinnedUntil.Remove(key);
        foreach (nint key in programmaticIgnoreUntil.Where(p => !aliveHandles.Contains(p.Key) || now >= p.Value).Select(p => p.Key).ToArray())
            programmaticIgnoreUntil.Remove(key);
        foreach (nint key in autoRestoreCountThisRound.Keys.Where(k => !aliveHandles.Contains(k)).ToArray())
            autoRestoreCountThisRound.Remove(key);
    }

    private static List<WindowPositionEntry> CaptureEntries(
        IReadOnlyList<WindowInspectInfo> windows,
        WindowRescueSettings rescueSettings,
        IReadOnlyList<MonitorState> monitors,
        DateTimeOffset now)
    {
        var list = new List<WindowPositionEntry>();
        foreach (WindowInspectInfo w in windows)
        {
            if (!WindowPositionEvaluator.IsPositionTrackable(w, rescueSettings, monitors, out _)) continue;
            if (!w.IsIconic && WindowRescueEvaluator.EvaluateAnomaly(w, rescueSettings, monitors, out _) != WindowAnomalyKind.None) continue;
            list.Add(WindowPositionEntry.FromWindow(w, monitors, now));
            if (list.Count >= WindowPositionsDocument.MaxWindowsPerTopology) break;
        }
        return list;
    }

    private bool UpsertBaselineEntry(
        string topoKey,
        IReadOnlyList<MonitorState> monitors,
        WindowInspectInfo live,
        IReadOnlyList<WindowInspectInfo> allTrackable,
        DateTimeOffset now,
        bool onlyIfUntracked = false)
    {
        if (!document.TopologyBaselines.TryGetValue(topoKey, out TopologyBaseline? baseline))
        {
            baseline = new TopologyBaseline
            {
                TopologyKey = topoKey,
                UpdatedAt = now,
                Monitors = monitors.ToList(),
                Windows = new List<WindowPositionEntry>()
            };
            document.TopologyBaselines[topoKey] = baseline;
        }

        var updatedEntry = WindowPositionEntry.FromWindow(live, monitors, now);
        var matchList = allTrackable.Any(w => w.Handle == live.Handle)
            ? allTrackable
            : allTrackable.Append(live).ToList();
        var matched = WindowPositionEvaluator.MatchWindows(matchList, baseline.Windows);
        if (matched.TryGetValue(live.Handle, out WindowPositionEntry? existing))
        {
            if (onlyIfUntracked)
                return false;
            int idx = baseline.Windows.IndexOf(existing);
            if (idx >= 0) baseline.Windows[idx] = updatedEntry;
            else baseline.Windows.Add(updatedEntry);
        }
        else
        {
            baseline.Windows.Add(updatedEntry);
            if (baseline.Windows.Count > WindowPositionsDocument.MaxWindowsPerTopology)
            {
                baseline.Windows = baseline.Windows
                    .OrderByDescending(e => e.CapturedAt)
                    .Take(WindowPositionsDocument.MaxWindowsPerTopology)
                    .ToList();
            }
        }
        baseline.UpdatedAt = now;
        baseline.Monitors = monitors.ToList();
        TrimBaselines();
        return true;
    }

    private void TrimBaselines()
    {
        if (document.TopologyBaselines.Count <= WindowPositionsDocument.MaxTopologies) return;
        foreach (string obsoleteKey in document.TopologyBaselines
            .OrderByDescending(kv => kv.Value.UpdatedAt)
            .Skip(WindowPositionsDocument.MaxTopologies)
            .Select(kv => kv.Key)
            .ToArray())
        {
            document.TopologyBaselines.Remove(obsoleteKey);
        }
    }

    private void MarkDirtyAndSchedulePersist()
    {
        dirty = true;
        if (persistDebounceTimer is not null)
        {
            persistDebounceTimer.Stop();
            persistDebounceTimer.Start();
        }
        else if (!enableTimers)
        {
            PersistDocumentNow();
        }
    }

    private void LoadDocument()
    {
        if (!File.Exists(positionsPath)) return;
        try
        {
            using var stream = new FileStream(positionsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is < 2 or > 16 * 1024 * 1024)
                throw new InvalidDataException("window-positions.json 为空或超过 16 MB。");
            var loaded = JsonSerializer.Deserialize<WindowPositionsDocument>(stream, StoreJsonOptions)
                ?? throw new InvalidDataException("window-positions.json 解析为空。");
            if (loaded.FormatVersion != WindowPositionsDocument.CurrentFormatVersion)
                throw new InvalidDataException($"不支持的 window-positions.json 版本 {loaded.FormatVersion}。");

            loaded.TopologyBaselines ??= new(StringComparer.Ordinal);
            var cleanBaselines = new Dictionary<string, TopologyBaseline>(StringComparer.Ordinal);
            foreach (var (k, v) in loaded.TopologyBaselines)
            {
                if (string.IsNullOrWhiteSpace(k) || v is null) continue;
                v.TopologyKey = k;
                v.Monitors ??= new();
                v.Windows = (v.Windows ?? new()).Where(w => w is not null).Take(WindowPositionsDocument.MaxWindowsPerTopology).ToList();
                cleanBaselines[k] = v;
            }
            loaded.TopologyBaselines = cleanBaselines;

            loaded.Presets = (loaded.Presets ?? new())
                .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Name))
                .Take(WindowPositionsDocument.MaxPresets)
                .ToList();
            foreach (WindowPositionPreset preset in loaded.Presets)
            {
                preset.Monitors ??= new();
                preset.Windows = (preset.Windows ?? new()).Where(w => w is not null).Take(WindowPositionsDocument.MaxWindowsPerTopology).ToList();
            }
            document = loaded;
            TrimBaselines();
        }
        catch (Exception ex)
        {
            string? backup = TryBackupCorruptDocument();
            store.AppendActivityLog(backup is not null
                ? $"[窗口防漂移] 读取 window-positions.json 失败，已备份损坏文件至 {Path.GetFileName(backup)}：{ex.Message}"
                : $"[窗口防漂移] 读取 window-positions.json 失败：{ex.Message}");
            document = new WindowPositionsDocument();
        }
    }

    private string? TryBackupCorruptDocument()
    {
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string suffix = Guid.NewGuid().ToString("N")[..6];
            string backup = Path.Combine(store.RootPath, $"window-positions.corrupt-{stamp}-{suffix}.json");
            File.Copy(positionsPath, backup, overwrite: false);
            return backup;
        }
        catch { return null; }
    }

    private void PersistDocumentNow(bool forceSync = false)
    {
        try
        {
            dirty = false;
            string json = JsonSerializer.Serialize(document, StoreJsonOptions);
            if (enableTimers && !forceSync)
            {
                store.AsyncWriter.EnqueueText(positionsPath, json,
                    ex => store.AppendActivityLog("[窗口防漂移] 异步保存 window-positions.json 失败：" + ex.Message));
            }
            else
            {
                LayoutStore.AtomicWriteText(positionsPath, json);
            }
        }
        catch (Exception ex)
        {
            store.AppendActivityLog("[窗口防漂移] 保存 window-positions.json 失败：" + ex.Message);
        }
    }

    private static string FormatProc(WindowInspectInfo w) =>
        string.IsNullOrWhiteSpace(w.ProcessName) ? $"PID:{w.ProcessId}" : w.ProcessName;

    private static string FormatTitle(WindowInspectInfo w) =>
        string.IsNullOrWhiteSpace(w.Title) ? "(无标题)" : w.Title;

    private void RaiseStateChanged() => StateChanged?.Invoke();

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stageCommitTimer?.Stop();
        stageCommitTimer?.Dispose();
        persistDebounceTimer?.Stop();
        persistDebounceTimer?.Dispose();
        foregroundWatchTimer?.Stop();
        foregroundWatchTimer?.Dispose();
        if (dirty) PersistDocumentNow();
        if (enableTimers) store.FlushAsyncWrites(TimeSpan.FromMilliseconds(1000));
    }
}
