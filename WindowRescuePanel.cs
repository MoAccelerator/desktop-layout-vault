using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>
/// Dark Cyber-Teal unified control panel for Layer 2 (Window Drift Guard & Presets) and Layer 1 (Anomaly Rescue).
/// Uses UiTheme cached fonts exclusively (zero local Font allocations) and scales cleanly across DPI levels.
/// </summary>
internal sealed class WindowRescuePanel : UserControl
{
    private static readonly int[] DriftBaseColWidths = [86, 74, 172, 184, 184, 110];
    private static readonly int[] WindowsBaseColWidths = [132, 104, 200, 215, 215, 280];
    private static readonly int[] HistoryBaseColWidths = [128, 112, 185, 122, 268, 260];

    private readonly WindowRescueController controller;
    private readonly Func<WindowRescueSettings, bool> saveAndApplyRescueSettings;
    private readonly Func<WindowPositionGuardSettings, bool> saveAndApplyGuardSettings;
    private readonly Action<string> setStatus;
    private readonly Func<IWin32Window?> dialogOwner;

    // Top control card
    private readonly StatusPill guardBadge = new("守护运行中", UiTheme.Accent);
    private readonly Label summaryLabel = UiTheme.MakeLabel("准备扫描顶层窗口…", UiTheme.Body, UiTheme.TextMuted);
    private readonly VaultButton scanButton = new("立即扫描");
    private readonly VaultButton captureBaselineButton = new("记录当前窗口位置");
    private readonly VaultButton restoreAllButton = new("一键归位/召回", ButtonKind.Primary);
    private readonly VaultButton undoRestoreButton = new("撤回上次归位", ButtonKind.Subtle);

    private readonly HotkeyRecorder hotkeyRecorder = new();
    private readonly VaultButton applyHotkeyButton = new("应用快捷键");
    private readonly VaultButton removeHotkeyButton = new("移除快捷键", ButtonKind.Subtle);
    private readonly StatusPill hotkeyBadge = new("未设置快捷键", UiTheme.TextMuted);

    private readonly DarkTabs tabs = new() { Dock = DockStyle.Fill };

    // Tab 0: Window drift guard & presets
    private readonly ToggleSwitch onlyDriftedToggle = new("仅显示已漂移") { Checked = false, Margin = new Padding(0, 2, 14, 2) };
    private readonly ToggleSwitch lockBaselineToggle = new("锁定基线（暂停自动学习拖动，唤醒时还原手动改动）") { Margin = new Padding(0, 2, 14, 2) };
    private readonly Label driftTopologyHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly ListView driftList;
    private readonly VaultButton restoreSelectedDriftButton = new("归位选中窗口", ButtonKind.Primary);
    private readonly VaultButton updateSelectedBaselineButton = new("更新选中基线");
    private readonly VaultButton ignoreDriftProcessButton = new("忽略此进程");

    private readonly Label presetCountLabel = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly ListBox presetsList = CreateDarkListBox();
    private readonly VaultButton savePresetButton = new("保存当前为预设");
    private readonly VaultButton restorePresetButton = new("恢复选中预设", ButtonKind.Primary);
    private readonly VaultButton renamePresetButton = new("重命名");
    private readonly VaultButton deletePresetButton = new("删除", ButtonKind.Danger);

    // Tab 1: Anomaly monitoring (v1.4.0 preserved)
    private readonly ToggleSwitch onlyAnomaliesToggle = new("仅显示异常窗口") { Checked = true, Margin = new Padding(0, 2, 16, 2) };
    private readonly Label windowCountHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly ListView windowsList;
    private readonly VaultButton rescueSelectedButton = new("召回选中窗口", ButtonKind.Primary);
    private readonly VaultButton ignoreProcessButton = new("忽略此进程");
    private readonly VaultButton ignoreClassButton = new("忽略此类名");

    // Tab 2: Unified recovery history
    private readonly ListView historyList;
    private readonly VaultButton clearHistoryButton = new("清空日志", ButtonKind.Danger);

    // Tab 3: Settings & whitelists (Layer 2 + Layer 1 toggles + threshold)
    private readonly ToggleSwitch posEnabledToggle = new("启用窗口防漂移与位置/大小记忆");
    private readonly ToggleSwitch posAutoWakeToggle = new("唤醒 / 切屏 / 远程后自动归位漂移窗口");
    private readonly ToggleSwitch posLockBaselineToggle = new("锁定基线（暂停自动学习拖动，唤醒时还原；手动记录/更新仍生效）");
    private readonly ToggleSwitch posSyncSizeToggle = new("同步恢复窗口尺寸与最大化状态");
    private readonly ToggleSwitch posMinNormalToggle = new("最小化窗口仅修复还原位置（不强行弹出）");
    private readonly TextBox thresholdInput = new()
    {
        Text = "8", MaxLength = 4, BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface,
        ForeColor = UiTheme.Text, Font = UiTheme.Mono, TextAlign = HorizontalAlignment.Center, Dock = DockStyle.Fill
    };
    private RoundedPanel? thresholdBox;
    private readonly VaultButton applyThresholdButton = new("应用");

    private readonly ToggleSwitch enabledToggle = new("启用异常窗口守护");
    private readonly ToggleSwitch autoWakeToggle = new("屏幕切换 / 唤醒 / 远程会话后自动巡检（1.5s / 4s / 7.5s）");
    private readonly ToggleSwitch activateToggle = new("窗口激活或取消最小化时零延迟拦截");
    private readonly ToggleSwitch flatBarToggle = new("修复浏览器异常扁条塌陷（Chrome / Edge 等）");
    private readonly ToggleSwitch gameSilentToggle = new("全屏 / 无边框游戏前台静默保护");
    private readonly ToggleSwitch excludeOwnedToggle = new("排除附属弹窗（Owned Windows）");
    private readonly ToggleSwitch notificationsToggle = new("自动召回/归位后显示托盘气泡通知");

    private readonly Label processCountLabel = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly ListBox ignoredProcessesList = CreateDarkListBox();
    private readonly VaultButton addProcessButton = new("添加");
    private readonly VaultButton removeProcessButton = new("移除选中");
    private readonly VaultButton resetProcessButton = new("恢复默认", ButtonKind.Subtle);

    private readonly Label classCountLabel = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly ListBox ignoredClassesList = CreateDarkListBox();
    private readonly VaultButton addClassButton = new("添加");
    private readonly VaultButton removeClassButton = new("移除选中");
    private readonly VaultButton resetClassButton = new("恢复默认", ButtonKind.Subtle);

    private readonly ImageList rowHeightList = new() { ImageSize = new Size(1, 28) };
    private readonly ToolTip panelTips = new() { AutoPopDelay = 12000, InitialDelay = 350 };
    private readonly bool[] dirtySubTabs = [true, true, true, true];
    private bool suppressEvents;
    private bool populatingLists;
    private string? lastUndoTooltip;

    public WindowRescuePanel(
        WindowRescueController controller,
        Func<WindowRescueSettings, bool> saveAndApplyRescueSettings,
        Func<WindowPositionGuardSettings, bool> saveAndApplyGuardSettings,
        Action<string> setStatus,
        Func<IWin32Window?> dialogOwner)
    {
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.saveAndApplyRescueSettings = saveAndApplyRescueSettings ?? throw new ArgumentNullException(nameof(saveAndApplyRescueSettings));
        this.saveAndApplyGuardSettings = saveAndApplyGuardSettings ?? throw new ArgumentNullException(nameof(saveAndApplyGuardSettings));
        this.setStatus = setStatus ?? throw new ArgumentNullException(nameof(setStatus));
        this.dialogOwner = dialogOwner ?? throw new ArgumentNullException(nameof(dialogOwner));

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = UiTheme.Background;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;

        driftList = CreateRescueListView(
            ListMode.Drift,
            ("状态", DriftBaseColWidths[0]),
            ("进程", DriftBaseColWidths[1]),
            ("窗口标题", DriftBaseColWidths[2]),
            ("当前位置与大小", DriftBaseColWidths[3]),
            ("已记录位置与大小", DriftBaseColWidths[4]),
            ("偏移 Δ", DriftBaseColWidths[5]));
        driftList.SmallImageList = rowHeightList;
        driftList.SelectedIndexChanged += (_, _) =>
        {
            if (populatingLists) return;
            UpdateDriftActionButtons();
            if (SelectedDriftEvaluation() is { } eval)
            {
                string full = $"{eval.Window.ProcessName} · {eval.Window.Title}：{eval.Reason}";
                setStatus(full);
            }
        };

        windowsList = CreateRescueListView(
            ListMode.Anomaly,
            ("状态", WindowsBaseColWidths[0]),
            ("进程", WindowsBaseColWidths[1]),
            ("窗口标题", WindowsBaseColWidths[2]),
            ("当前矩形", WindowsBaseColWidths[3]),
            ("Normal 位置", WindowsBaseColWidths[4]),
            ("判定原因", WindowsBaseColWidths[5]));
        windowsList.SmallImageList = rowHeightList;
        windowsList.SelectedIndexChanged += (_, _) =>
        {
            if (populatingLists) return;
            UpdateWindowActionButtons();
            if (SelectedEvaluation() is { } eval)
            {
                string full = $"{eval.Window.ProcessName} · {eval.Window.Title}：{eval.Reason}";
                setStatus(full);
            }
        };

        historyList = CreateRescueListView(
            ListMode.History,
            ("时间", HistoryBaseColWidths[0]),
            ("触发源", HistoryBaseColWidths[1]),
            ("窗口", HistoryBaseColWidths[2]),
            ("异常类型", HistoryBaseColWidths[3]),
            ("修复前 → 后坐标", HistoryBaseColWidths[4]),
            ("结果与详情", HistoryBaseColWidths[5]));
        historyList.SmallImageList = rowHeightList;
        historyList.SelectedIndexChanged += (_, _) =>
        {
            if (populatingLists) return;
            if (historyList.SelectedItems.Count > 0 && historyList.SelectedItems[0].Tag is WindowRescueRecord rec)
            {
                string full = $"{rec.Timestamp.LocalDateTime:MM-dd HH:mm:ss} | {rec.ProcessName}（{WindowRescueEvaluator.AnomalyDisplayName(rec.Anomaly)}）| {WindowRescueEvaluator.OutcomeDisplayName(rec.Outcome)}：{rec.Details}";
                setStatus(full);
            }
        };

        BuildLayout();
        WireEvents();
        RefreshFromController();

        ResumeLayout(false);
        PerformLayout();
    }

    public int ActiveSubTabIndex => tabs.SelectedIndex;

    public void SelectSubTab(int index)
    {
        if (index is >= 0 and < 4)
            tabs.SelectedIndex = index;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyDpiMetrics();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ApplyDpiMetrics();
    }

    private void ApplyDpiMetrics()
    {
        if (IsDisposed) return;
        int rowHeight = Math.Max(22, UiTheme.ScaleLogical(this, 28));
        if (rowHeightList.ImageSize.Height != rowHeight)
            rowHeightList.ImageSize = new Size(1, rowHeight);

        int itemHeight = Math.Max(20, UiTheme.ScaleLogical(this, 26));
        ignoredProcessesList.ItemHeight = itemHeight;
        ignoredClassesList.ItemHeight = itemHeight;
        presetsList.ItemHeight = Math.Max(28, UiTheme.ScaleLogical(this, 44));
        hotkeyRecorder.Size = new Size(UiTheme.ScaleLogical(this, 212), UiTheme.ScaleLogical(this, 34));
        if (thresholdBox is not null)
            thresholdBox.Size = new Size(UiTheme.ScaleLogical(this, 64), UiTheme.ScaleLogical(this, 30));

        for (int i = 0; i < DriftBaseColWidths.Length - 1 && i < driftList.Columns.Count; i++)
            driftList.Columns[i].Width = UiTheme.ScaleLogical(this, DriftBaseColWidths[i]);
        for (int i = 0; i < WindowsBaseColWidths.Length - 1 && i < windowsList.Columns.Count; i++)
            windowsList.Columns[i].Width = UiTheme.ScaleLogical(this, WindowsBaseColWidths[i]);
        for (int i = 0; i < HistoryBaseColWidths.Length - 1 && i < historyList.Columns.Count; i++)
            historyList.Columns[i].Width = UiTheme.ScaleLogical(this, HistoryBaseColWidths[i]);
        UiTheme.FitLastColumn(driftList);
        UiTheme.FitLastColumn(windowsList);
        UiTheme.FitLastColumn(historyList);
    }

    public void RefreshFromController()
    {
        if (IsDisposed) return;
        WindowRescueSettings rescue = controller.Settings;
        WindowPositionGuardSettings guard = controller.PositionGuard.GuardSettings;
        HotkeyState hk = controller.CurrentHotkeyState;

        int anomalies = controller.AnomalyCount;
        int drifted = controller.PositionGuard.DriftedCount;
        int tracked = controller.PositionGuard.TrackedCount;
        bool anyEnabled = rescue.Enabled || guard.Enabled;

        if (!anyEnabled)
        {
            guardBadge.Set("守护已暂停", UiTheme.TextMuted);
        }
        else if (controller.IsGameModeActive)
        {
            guardBadge.Set("游戏静默保护中", UiTheme.Violet);
        }
        else if (anomalies > 0 || drifted > 0)
        {
            guardBadge.Set($"已记忆 {tracked} 窗 · 漂移 {drifted} · 异常 {anomalies}", UiTheme.Amber);
        }
        else
        {
            guardBadge.Set($"守护运行中 · 已记忆 {tracked} 窗", UiTheme.Accent);
        }

        string summaryText = controller.PositionGuard.IsDisplayOffOrLocked
            ? "息屏/锁屏防污染冻结中"
            : anomalies > 0 || drifted > 0
                ? "可一键归位并召回，支持单步撤回"
                : "窗口位置与可见状态正常";
        if (!StringComparer.Ordinal.Equals(summaryLabel.Text, summaryText))
            summaryLabel.Text = summaryText;

        restoreAllButton.Enabled = anomalies > 0 || drifted > 0;
        undoRestoreButton.Enabled = controller.PositionGuard.HasUndoBatch;
        string undoTip;
        if (controller.PositionGuard.LastUndoBatch is { } undo)
        {
            bool isManual = ReferenceEquals(undo, controller.PositionGuard.LastManualUndoBatch);
            string kindTag = isManual ? "手动操作" : "自动巡检";
            string extra = isManual && controller.PositionGuard.LastAutoUndoBatch is not null
                ? "（撤回后仍保留上一自动巡检撤回批）" : "";
            undoTip = $"撤回{kindTag}“{undo.SourceName}”（{undo.Items.Count} 个窗口，{undo.Timestamp.LocalDateTime:HH:mm:ss}）{extra}";
        }
        else
        {
            undoTip = "暂无可撤回的窗口归位操作。";
        }
        if (!StringComparer.Ordinal.Equals(lastUndoTooltip, undoTip))
        {
            lastUndoTooltip = undoTip;
            panelTips.SetToolTip(undoRestoreButton, undoTip);
        }

        // Hotkey recorder & badge
        if (!hotkeyRecorder.IsRecording && !hotkeyRecorder.HasUnappliedDraft)
            hotkeyRecorder.SetAppliedHotkey(rescue.Hotkey);
        UpdateHotkeyButtons(rescue.Hotkey, hk);
        if (!hotkeyRecorder.IsRecording)
            ApplyHotkeyBadge(hk);

        // 4 tab titles with live counts (DarkTabs.SetTitle is a no-op when unchanged)
        tabs.SetTitle(0, drifted > 0 ? $"窗口防漂移与预设 ({drifted})" : "窗口防漂移与预设");
        tabs.SetTitle(1, anomalies > 0 ? $"异常窗口监测 ({anomalies})" : "异常窗口监测");
        tabs.SetTitle(2, controller.History.Count > 0 ? $"历史恢复日志 ({controller.History.Count})" : "历史恢复日志");

        // Lazy sub-tab refresh: mark all sub-tabs dirty and rebuild ONLY the active sub-tab immediately.
        for (int i = 0; i < dirtySubTabs.Length; i++) dirtySubTabs[i] = true;
        RefreshActiveSubTab();
    }

    private void RefreshActiveSubTab()
    {
        if (IsDisposed) return;
        int idx = tabs.SelectedIndex;
        if (idx < 0 || idx >= dirtySubTabs.Length || !dirtySubTabs[idx]) return;
        dirtySubTabs[idx] = false;
        switch (idx)
        {
            case 0:
                SyncBaselineLockToggle(controller.PositionGuard.GuardSettings);
                PopulateDriftList();
                PopulatePresetsList();
                break;
            case 1:
                PopulateWindowsList();
                break;
            case 2:
                PopulateHistoryList();
                break;
            case 3:
                PopulateSettingsControls(controller.Settings, controller.PositionGuard.GuardSettings);
                break;
        }
    }

    private void SyncBaselineLockToggle(WindowPositionGuardSettings guard)
    {
        bool baselineLocked = guard.LockBaseline || !guard.AutoTrackUserMoves;
        if (lockBaselineToggle.Checked == baselineLocked) return;
        suppressEvents = true;
        try { lockBaselineToggle.Checked = baselineLocked; }
        finally { suppressEvents = false; }
    }

    private void ApplyHotkeyBadge(HotkeyState hk)
    {
        Color hkColor = hk.Status switch
        {
            HotkeyStatus.Registered => UiTheme.Accent,
            HotkeyStatus.Conflict => UiTheme.Amber,
            HotkeyStatus.Invalid or HotkeyStatus.Error => UiTheme.Danger,
            _ => UiTheme.TextMuted
        };
        hotkeyBadge.Set(hk.Message, hkColor);
    }

    private void UpdateHotkeyButtons(string savedHotkey, HotkeyState hk)
    {
        removeHotkeyButton.Enabled = !string.IsNullOrEmpty(savedHotkey) || !string.IsNullOrEmpty(hotkeyRecorder.DraftHotkey);
        applyHotkeyButton.Enabled = hotkeyRecorder.HasUnappliedDraft
            || !StringComparer.OrdinalIgnoreCase.Equals(hotkeyRecorder.DraftHotkey, savedHotkey)
            || hk.Status is HotkeyStatus.Conflict or HotkeyStatus.Error;
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            BackColor = UiTheme.Background, Margin = Padding.Empty, Padding = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        root.Controls.Add(BuildControlCard(), 0, 0);
        root.Controls.Add(BuildTabsCard(), 0, 1);
        Controls.Add(root);
    }

    private Control BuildControlCard()
    {
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 10, 0, 0), Padding = new Padding(16, 10, 16, 10)
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2,
            BackColor = card.BackColor, Margin = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Row 0: Guard status pill + summary | 4 action buttons
        var statusFlow = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Dock = DockStyle.Fill,
            BackColor = card.BackColor, Margin = new Padding(0, 2, 0, 8)
        };
        guardBadge.Margin = new Padding(0, 3, 10, 0);
        summaryLabel.Margin = new Padding(0, 6, 0, 0);
        statusFlow.Controls.AddRange([guardBadge, summaryLabel]);
        grid.Controls.Add(statusFlow, 0, 0);

        var topActions = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right,
            BackColor = card.BackColor, Margin = new Padding(8, 0, 0, 8)
        };
        foreach (var btn in new[] { scanButton, captureBaselineButton, restoreAllButton, undoRestoreButton })
        {
            btn.MinimumSize = new Size(68, 32);
            btn.Padding = new Padding(10, 4, 10, 4);
            btn.Margin = new Padding(0, 0, 6, 0);
        }
        undoRestoreButton.Margin = Padding.Empty;
        topActions.Controls.AddRange([scanButton, captureBaselineButton, restoreAllButton, undoRestoreButton]);
        grid.Controls.Add(topActions, 1, 0);

        // Row 1: Global hotkey recorder (preserved unchanged)
        var hotkeyFlow = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Dock = DockStyle.Fill,
            BackColor = card.BackColor, Margin = new Padding(0, 2, 0, 0)
        };
        var hkLabel = UiTheme.MakeLabel("全局快捷键", UiTheme.BodyBold, UiTheme.TextMuted);
        hkLabel.Margin = new Padding(0, 8, 10, 0);
        hotkeyRecorder.Size = new Size(212, 34);
        hotkeyRecorder.Margin = new Padding(0, 0, 10, 0);
        panelTips.SetToolTip(hotkeyRecorder, "点击后按下组合键录制（字母/数字需至少两个修饰键，例如 Ctrl+Alt+R）；Esc 取消，Backspace 清空。");
        applyHotkeyButton.Margin = new Padding(0, 0, 8, 0);
        removeHotkeyButton.Margin = new Padding(0, 0, 12, 0);
        hotkeyBadge.Margin = new Padding(0, 5, 0, 0);
        hotkeyFlow.Controls.AddRange([hkLabel, hotkeyRecorder, applyHotkeyButton, removeHotkeyButton, hotkeyBadge]);
        grid.Controls.Add(hotkeyFlow, 0, 1);
        grid.SetColumnSpan(hotkeyFlow, 2);

        card.Controls.Add(grid);
        return card;
    }

    private Control BuildTabsCard()
    {
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, Margin = new Padding(0, 10, 0, 0), Padding = new Padding(14, 10, 14, 10)
        };
        tabs.AddPage("窗口防漂移与预设", BuildDriftTab());
        tabs.AddPage("异常窗口监测", BuildWindowsTab());
        tabs.AddPage("历史恢复日志", BuildHistoryTab());
        tabs.AddPage("守护设置与忽略名单", BuildSettingsTab());
        card.Controls.Add(tabs);
        return card;
    }

    private Control BuildDriftTab()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Top filter & topology hint row
        var topBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = new Padding(0, 0, 0, 6)
        };
        topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var toggles = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = UiTheme.Card, Margin = Padding.Empty };
        toggles.Controls.AddRange([onlyDriftedToggle, lockBaselineToggle]);
        topBar.Controls.Add(toggles, 0, 0);
        driftTopologyHint.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        driftTopologyHint.Margin = new Padding(8, 7, 2, 0);
        topBar.Controls.Add(driftTopologyHint, 1, 0);
        page.Controls.Add(topBar, 0, 0);

        // Main split: 71% Left drift comparison table + 29% Right named presets card
        var split = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 74));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Left: Drift list + bottom action row
        var leftGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            BackColor = UiTheme.Card, Margin = new Padding(0, 0, 12, 0)
        };
        leftGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        leftGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var listFrame = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 8, Padding = new Padding(1), Margin = Padding.Empty
        };
        listFrame.Controls.Add(driftList);
        leftGrid.Controls.Add(listFrame, 0, 0);

        var leftActions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = UiTheme.Card, Margin = new Padding(0, 8, 0, 0) };
        ignoreDriftProcessButton.Margin = Padding.Empty;
        leftActions.Controls.AddRange([restoreSelectedDriftButton, updateSelectedBaselineButton, ignoreDriftProcessButton]);
        leftGrid.Controls.Add(leftActions, 0, 1);
        split.Controls.Add(leftGrid, 0, 0);

        // Right: Named presets card
        var presetCard = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Canvas, 0.45F),
            Padding = new Padding(12, 10, 12, 10), Margin = Padding.Empty, Radius = 10
        };
        var presetGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            BackColor = presetCard.BackColor, Margin = Padding.Empty
        };
        presetGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        presetGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        presetGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var presetHead = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = presetCard.BackColor, Margin = new Padding(0, 0, 0, 6) };
        presetHead.Controls.Add(UiTheme.MakeLabel("命名预设", UiTheme.Subheading, UiTheme.Text));
        presetCountLabel.Margin = new Padding(8, 3, 0, 0);
        presetHead.Controls.Add(presetCountLabel);
        presetGrid.Controls.Add(presetHead, 0, 0);

        presetsList.DrawMode = DrawMode.OwnerDrawFixed;
        presetsList.ItemHeight = 42;
        presetsList.DrawItem += DrawPresetItem;
        presetsList.SelectedIndexChanged += (_, _) => UpdatePresetActionButtons();
        var presetFrame = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 8, Padding = new Padding(4), Margin = Padding.Empty
        };
        presetFrame.Controls.Add(presetsList);
        presetGrid.Controls.Add(presetFrame, 0, 1);

        // Neat 2x2 equal-width button grid for presets
        var presetButtons = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 2,
            BackColor = presetCard.BackColor, Margin = new Padding(0, 8, 0, 0), Padding = Padding.Empty
        };
        presetButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        presetButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        presetButtons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        presetButtons.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        foreach (var btn in new[] { savePresetButton, restorePresetButton, renamePresetButton, deletePresetButton })
        {
            btn.AutoSize = false;
            btn.Dock = DockStyle.Fill;
            btn.MinimumSize = new Size(0, 30);
            btn.Height = UiTheme.ScaleLogical(this, 32);
            btn.Padding = new Padding(6, 4, 6, 4);
        }
        savePresetButton.Margin = new Padding(0, 0, 4, 6);
        restorePresetButton.Margin = new Padding(4, 0, 0, 6);
        renamePresetButton.Margin = new Padding(0, 0, 4, 0);
        deletePresetButton.Margin = new Padding(4, 0, 0, 0);
        presetButtons.Controls.Add(savePresetButton, 0, 0);
        presetButtons.Controls.Add(restorePresetButton, 1, 0);
        presetButtons.Controls.Add(renamePresetButton, 0, 1);
        presetButtons.Controls.Add(deletePresetButton, 1, 1);
        presetGrid.Controls.Add(presetButtons, 0, 2);

        presetCard.Controls.Add(presetGrid);
        split.Controls.Add(presetCard, 1, 0);

        page.Controls.Add(split, 0, 1);
        return page;
    }

    private Control BuildWindowsTab()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var filterBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = new Padding(0, 0, 0, 6)
        };
        filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        filterBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        filterBar.Controls.Add(onlyAnomaliesToggle, 0, 0);
        windowCountHint.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        windowCountHint.Margin = new Padding(0, 7, 2, 0);
        filterBar.Controls.Add(windowCountHint, 1, 0);
        page.Controls.Add(filterBar, 0, 0);

        var listFrame = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 8, Padding = new Padding(1), Margin = Padding.Empty
        };
        listFrame.Controls.Add(windowsList);
        page.Controls.Add(listFrame, 0, 1);

        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = new Padding(0, 8, 0, 0)
        };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = UiTheme.Card, Margin = Padding.Empty };
        ignoreClassButton.Margin = Padding.Empty;
        actions.Controls.AddRange([rescueSelectedButton, ignoreProcessButton, ignoreClassButton]);
        bottomBar.Controls.Add(actions, 0, 0);
        var safetyNote = UiTheme.MakeLabel("仅移动通过异常判定的窗口，绝不误伤正常应用、上方副屏与全屏游戏", UiTheme.Small, UiTheme.TextDim);
        safetyNote.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        safetyNote.Margin = new Padding(12, 9, 2, 0);
        bottomBar.Controls.Add(safetyNote, 1, 0);
        page.Controls.Add(bottomBar, 0, 2);
        return page;
    }

    private Control BuildHistoryTab()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var listFrame = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 8, Padding = new Padding(1), Margin = Padding.Empty
        };
        listFrame.Controls.Add(historyList);
        page.Controls.Add(listFrame, 0, 0);

        var bottomBar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = new Padding(0, 8, 0, 0)
        };
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottomBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var note = UiTheme.MakeLabel("统一记录异常召回与防漂移归位（最近 200 条），选中行可在底部查看完整详情", UiTheme.Small, UiTheme.TextDim);
        note.Margin = new Padding(2, 9, 0, 0);
        bottomBar.Controls.Add(note, 0, 0);
        clearHistoryButton.Margin = Padding.Empty;
        bottomBar.Controls.Add(clearHistoryButton, 1, 0);
        page.Controls.Add(bottomBar, 0, 1);
        return page;
    }

    private Control BuildSettingsTab()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 28));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Left: Scrollable settings card (Layer 2 drift guard + Layer 1 rescue)
        var togglesCard = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Canvas, 0.45F),
            Padding = new Padding(14, 10, 14, 10), Margin = new Padding(0, 0, 10, 0), Radius = 10
        };
        var togglesGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            BackColor = togglesCard.BackColor, Margin = Padding.Empty
        };
        togglesGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        togglesGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        togglesGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        togglesGrid.Controls.Add(UiTheme.MakeLabel("守护开关与安全策略", UiTheme.Subheading, UiTheme.Text), 0, 0);

        var togglesFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, BackColor = togglesCard.BackColor, Margin = new Padding(0, 8, 0, 4)
        };
        UiTheme.UseDarkScrollbars(togglesFlow);

        var driftSecLabel = UiTheme.MakeLabel("窗口防漂移与位置/大小记忆", UiTheme.SmallBold, UiTheme.Accent);
        driftSecLabel.Margin = new Padding(0, 2, 0, 4);
        togglesFlow.Controls.Add(driftSecLabel);

        foreach (ToggleSwitch toggle in new[]
        {
            posEnabledToggle, posAutoWakeToggle, posLockBaselineToggle, posSyncSizeToggle, posMinNormalToggle
        })
        {
            toggle.Margin = new Padding(0, 2, 0, 5);
            togglesFlow.Controls.Add(toggle);
        }

        // Drift threshold row
        var thresholdRow = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, BackColor = togglesCard.BackColor, Margin = new Padding(0, 2, 0, 10)
        };
        var thresholdLabel = UiTheme.MakeLabel("漂移触发阈值（px，4–200）", UiTheme.Body, UiTheme.TextMuted);
        thresholdLabel.Margin = new Padding(0, 6, 8, 0);
        thresholdBox = new RoundedPanel
        {
            Size = new Size(64, 30), BackColor = UiTheme.Surface, BorderColor = UiTheme.Border,
            Radius = 7, Padding = new Padding(6, 5, 6, 4), Margin = new Padding(0, 0, 8, 0)
        };
        thresholdInput.Enter += (_, _) => { if (thresholdBox is not null) thresholdBox.BorderColor = UiTheme.Accent; };
        thresholdInput.Leave += (_, _) => { if (thresholdBox is not null) thresholdBox.BorderColor = UiTheme.Border; };
        thresholdInput.TextChanged += (_, _) =>
        {
            if (thresholdBox is not null)
                thresholdBox.BorderColor = thresholdInput.Focused ? UiTheme.Accent : UiTheme.Border;
        };
        thresholdInput.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ApplyDriftThreshold();
            }
        };
        thresholdBox.Controls.Add(thresholdInput);
        applyThresholdButton.MinimumSize = new Size(56, 30);
        applyThresholdButton.Padding = new Padding(10, 3, 10, 3);
        applyThresholdButton.Margin = Padding.Empty;
        thresholdRow.Controls.AddRange([thresholdLabel, thresholdBox, applyThresholdButton]);
        togglesFlow.Controls.Add(thresholdRow);

        var rescueSecLabel = UiTheme.MakeLabel("异常窗口恢复策略", UiTheme.SmallBold, UiTheme.Violet);
        rescueSecLabel.Margin = new Padding(0, 4, 0, 4);
        togglesFlow.Controls.Add(rescueSecLabel);

        foreach (ToggleSwitch toggle in new[]
        {
            enabledToggle, autoWakeToggle, activateToggle, flatBarToggle,
            gameSilentToggle, excludeOwnedToggle, notificationsToggle
        })
        {
            toggle.Margin = new Padding(0, 2, 0, 5);
            togglesFlow.Controls.Add(toggle);
        }
        togglesGrid.Controls.Add(togglesFlow, 0, 1);

        var footerNote = UiTheme.MakeLabel("修改立即保存至 settings.json；绝不擅自修改开机自启。", UiTheme.Small, UiTheme.TextDim);
        togglesGrid.Controls.Add(footerNote, 0, 2);
        togglesCard.Controls.Add(togglesGrid);
        page.Controls.Add(togglesCard, 0, 0);

        // Middle: Ignored Processes
        page.Controls.Add(BuildWhitelistCard(
            "忽略进程白名单", processCountLabel, ignoredProcessesList,
            addProcessButton, removeProcessButton, resetProcessButton,
            new Padding(0, 0, 10, 0)), 1, 0);

        // Right: Ignored Classes
        page.Controls.Add(BuildWhitelistCard(
            "忽略类名白名单", classCountLabel, ignoredClassesList,
            addClassButton, removeClassButton, resetClassButton,
            Padding.Empty), 2, 0);

        return page;
    }

    private static Control BuildWhitelistCard(
        string title,
        Label countLabel,
        ListBox listBox,
        VaultButton addButton,
        VaultButton removeButton,
        VaultButton resetButton,
        Padding margin)
    {
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Canvas, 0.45F),
            Padding = new Padding(12, 10, 12, 10), Margin = margin, Radius = 10
        };
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            BackColor = card.BackColor, Margin = Padding.Empty
        };
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var head = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = card.BackColor, Margin = new Padding(0, 0, 0, 6) };
        head.Controls.Add(UiTheme.MakeLabel(title, UiTheme.Subheading, UiTheme.Text));
        countLabel.Margin = new Padding(8, 3, 0, 0);
        head.Controls.Add(countLabel);
        grid.Controls.Add(head, 0, 0);

        var frame = new RoundedPanel
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 8, Padding = new Padding(4), Margin = Padding.Empty
        };
        frame.Controls.Add(listBox);
        grid.Controls.Add(frame, 0, 1);

        var buttons = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, WrapContents = true,
            BackColor = card.BackColor, Margin = new Padding(0, 8, 0, 0)
        };
        addButton.MinimumSize = new Size(52, 30);
        addButton.Padding = new Padding(9, 4, 9, 4);
        addButton.Margin = new Padding(0, 0, 6, 4);
        removeButton.MinimumSize = new Size(68, 30);
        removeButton.Padding = new Padding(9, 4, 9, 4);
        removeButton.Margin = new Padding(0, 0, 6, 4);
        resetButton.MinimumSize = new Size(64, 30);
        resetButton.Padding = new Padding(8, 4, 8, 4);
        resetButton.Margin = new Padding(0, 0, 0, 4);
        buttons.Controls.AddRange([addButton, removeButton, resetButton]);
        grid.Controls.Add(buttons, 0, 2);

        card.Controls.Add(grid);
        return card;
    }

    private void WireEvents()
    {
        tabs.SelectedIndexChanged += (_, _) => RefreshActiveSubTab();

        // Top card buttons
        scanButton.Click += (_, _) => RunSafe(() =>
        {
            controller.ScanAll(updateCache: true);
            int anomalies = controller.AnomalyCount;
            int drifted = controller.PositionGuard.DriftedCount;
            setStatus($"窗口扫描完成：异常 {anomalies} 个，漂移 {drifted} 个，已记忆 {controller.PositionGuard.TrackedCount} 窗。");
        });

        captureBaselineButton.Click += (_, _) => RunSafe(() =>
        {
            controller.PositionGuard.CaptureCurrentBaseline("面板手动记录基线");
        });

        restoreAllButton.Click += (_, _) => RunSafe(() =>
        {
            var (rescue, drift) = controller.RescueAndRestoreAll("手动一键归位/召回", userInitiated: true, suppressToast: true);
            int denied = rescue.AccessDenied + drift.AccessDenied;
            if (denied > 0 && rescue.Rescued == 0 && drift.Restored == 0)
            {
                VaultDialog.Show(dialogOwner(),
                    $"检测到 {denied} 个管理员权限窗口（UIPI 提权受限），当前普通权限无法移动。",
                    "管理员窗口受限", DialogKind.Warning);
            }
        });

        undoRestoreButton.Click += (_, _) => RunSafe(() =>
        {
            controller.PositionGuard.UndoLastRestore();
        });

        // Hotkey recorder
        hotkeyRecorder.RecordingStateChanged += isRec =>
        {
            controller.SetHotkeySuspended(isRec);
            if (isRec) hotkeyBadge.Set("录制中：请按下组合键（Esc 取消）", UiTheme.Sky);
        };
        hotkeyRecorder.RecordingCancelled += (_, _) =>
        {
            ApplyHotkeyBadge(controller.CurrentHotkeyState);
            UpdateHotkeyButtons(controller.Settings.Hotkey, controller.CurrentHotkeyState);
        };
        hotkeyRecorder.DraftChanged += (_, _) =>
        {
            UpdateHotkeyButtons(controller.Settings.Hotkey, controller.CurrentHotkeyState);
            hotkeyBadge.Set(
                string.IsNullOrEmpty(hotkeyRecorder.DraftHotkey)
                    ? "待应用：将移除全局快捷键"
                    : $"待应用：{hotkeyRecorder.DraftHotkey}（点击“应用快捷键”生效）",
                UiTheme.Sky);
        };
        hotkeyRecorder.ValidationError += message =>
        {
            hotkeyBadge.Set(message, UiTheme.Danger);
            setStatus(message);
        };

        applyHotkeyButton.Click += (_, _) => RunSafe(() => ApplyDraftHotkey(hotkeyRecorder.DraftHotkey));
        removeHotkeyButton.Click += (_, _) => RunSafe(() =>
        {
            hotkeyRecorder.SetAppliedHotkey("");
            ApplyDraftHotkey("");
        });

        // Tab 0: Drift & Presets
        onlyDriftedToggle.CheckedChanged += (_, _) => PopulateDriftList();
        lockBaselineToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(
            g => { g.LockBaseline = lockBaselineToggle.Checked; g.AutoTrackUserMoves = !lockBaselineToggle.Checked; },
            lockBaselineToggle.Checked
                ? "已锁定基线：暂停自动学习手动拖动，唤醒时按基线还原（手动记录/更新仍生效）。"
                : "已解除基线锁定：用户主动拖动窗口 1.5s 后自动更新基线。");

        restoreSelectedDriftButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedDriftEvaluation() is not { } eval) return;
            var attempt = controller.PositionGuard.RestoreSingleWindow(eval.Window.Handle, "手动归位选中", userInitiated: true);
            setStatus($"{eval.Window.ProcessName}：{attempt.Details}");
            if (attempt.Outcome == WindowRescueOutcome.AccessDeniedUipi)
                VaultDialog.Show(dialogOwner(), attempt.Details, "管理员窗口受限", DialogKind.Warning);
            else if (attempt.Outcome is WindowRescueOutcome.Failed or WindowRescueOutcome.VerificationFailed or WindowRescueOutcome.HungWindow)
                VaultDialog.Show(dialogOwner(), attempt.Details, "归位未完成", DialogKind.Warning);
        });

        updateSelectedBaselineButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedDriftEvaluation() is not { } eval) return;
            controller.PositionGuard.UpdateSingleWindowBaseline(eval.Window.Handle);
        });

        ignoreDriftProcessButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedDriftEvaluation() is not { } eval) return;
            AddIgnoredProcess(eval.Window.ProcessName);
        });

        savePresetButton.Click += (_, _) => RunSafe(() =>
        {
            string defaultName = $"窗口布局 · {DateTime.Now:MM-dd HH:mm}";
            string? name = UiTheme.PromptText(dialogOwner(), "保存当前窗口布局为预设", "输入预设名称（1–80 字符）", defaultName, 80);
            if (name is null) return;
            controller.PositionGuard.SaveCurrentAsPreset(name);
        });

        restorePresetButton.Click += (_, _) => RunSafe(() =>
        {
            if (presetsList.SelectedItem is not WindowPositionPreset preset) return;
            string currentTopo = controller.PositionGuard.CurrentTopologyKey;
            if (!string.IsNullOrEmpty(currentTopo) && !StringComparer.Ordinal.Equals(preset.TopologyKey, currentTopo))
            {
                if (VaultDialog.Show(dialogOwner(),
                    $"预设“{preset.Name}”记录于 {preset.Monitors.Count} 屏拓扑，与当前屏幕组合不一致。\n\n继续恢复将把窗口安全适配并钳制到当前活动屏幕工作区，原位置仍支持一键撤回。是否继续？",
                    "跨屏幕拓扑恢复预设", DialogKind.Warning, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes)
                {
                    return;
                }
            }
            controller.PositionGuard.RestorePreset(preset.Id, userInitiated: true);
        });

        renamePresetButton.Click += (_, _) => RunSafe(() =>
        {
            if (presetsList.SelectedItem is not WindowPositionPreset preset) return;
            string? name = UiTheme.PromptText(dialogOwner(), "重命名窗口预设", "输入新的预设名称", preset.Name, 80);
            if (name is null) return;
            controller.PositionGuard.RenamePreset(preset.Id, name);
        });

        deletePresetButton.Click += (_, _) => RunSafe(() =>
        {
            if (presetsList.SelectedItem is not WindowPositionPreset preset) return;
            if (VaultDialog.Show(dialogOwner(), $"删除预设“{preset.Name}”？\n仅删除该预设记录，不会移动任何窗口。", "删除窗口预设",
                DialogKind.Warning, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes) return;
            controller.PositionGuard.DeletePreset(preset.Id);
        });

        // Tab 1: Anomaly Monitoring
        onlyAnomaliesToggle.CheckedChanged += (_, _) => PopulateWindowsList();

        rescueSelectedButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedEvaluation() is not { } eval) return;
            var attempt = controller.RescueSingleWindow(eval.Window.Handle, "手动召回选中", userInitiated: true);
            setStatus($"{eval.Window.ProcessName}：{attempt.Details}");
            if (attempt.Outcome == WindowRescueOutcome.AccessDeniedUipi)
                VaultDialog.Show(dialogOwner(), attempt.Details, "管理员窗口受限", DialogKind.Warning);
            else if (attempt.Outcome is WindowRescueOutcome.Failed or WindowRescueOutcome.VerificationFailed or WindowRescueOutcome.HungWindow)
                VaultDialog.Show(dialogOwner(), attempt.Details, "召回未完成", DialogKind.Warning);
        });

        ignoreProcessButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedEvaluation() is not { } eval) return;
            AddIgnoredProcess(eval.Window.ProcessName);
        });

        ignoreClassButton.Click += (_, _) => RunSafe(() =>
        {
            if (SelectedEvaluation() is not { } eval) return;
            string cls = eval.Window.ClassName?.Trim() ?? "";
            if (cls.Length == 0) return;
            MutateRescueSettings(s =>
            {
                if (!s.IgnoredClasses.Any(c => StringComparer.OrdinalIgnoreCase.Equals(c?.Trim(), cls)))
                    s.IgnoredClasses.Add(cls);
            }, $"已将类名“{cls}”加入忽略白名单。");
            controller.ScanAll(updateCache: false);
        });

        // Tab 2: History
        clearHistoryButton.Click += (_, _) => RunSafe(() =>
        {
            if (controller.History.Count == 0) return;
            if (VaultDialog.Show(dialogOwner(), "清空所有窗口恢复与防漂移历史日志？", "清空日志",
                DialogKind.Warning, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes) return;
            controller.ClearHistory();
            setStatus("已清空窗口恢复历史日志。");
        });

        // Tab 3: Layer 2 guard toggles + threshold
        posEnabledToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(g => g.Enabled = posEnabledToggle.Checked,
            posEnabledToggle.Checked ? "已启用窗口防漂移与位置/大小记忆。" : "已暂停窗口防漂移记忆。");
        posAutoWakeToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(g => g.AutoRestoreOnWakeOrDisplayChange = posAutoWakeToggle.Checked,
            posAutoWakeToggle.Checked ? "已开启唤醒/切屏/远程后自动归位漂移窗口。" : "已关闭唤醒/切屏自动归位。");
        posLockBaselineToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(
            g => { g.LockBaseline = posLockBaselineToggle.Checked; g.AutoTrackUserMoves = !posLockBaselineToggle.Checked; },
            posLockBaselineToggle.Checked
                ? "已锁定基线：暂停自动学习手动拖动，唤醒时按基线还原（手动记录/更新仍生效）。"
                : "已解除基线锁定：用户主动拖动窗口 1.5s 后自动更新基线。");
        posSyncSizeToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(g => g.RestoreSizeAndMaximized = posSyncSizeToggle.Checked,
            posSyncSizeToggle.Checked ? "已开启同步恢复窗口尺寸与最大化状态。" : "已关闭尺寸与最大化同步（仅恢复位置）。");
        posMinNormalToggle.CheckedChanged += (_, _) => OnGuardToggleSetting(g => g.RestoreMinimizedNormalRect = posMinNormalToggle.Checked,
            posMinNormalToggle.Checked ? "已开启最小化窗口静默修复还原位置。" : "已关闭最小化窗口还原位置修复。");

        applyThresholdButton.Click += (_, _) => ApplyDriftThreshold();

        // Tab 3: Layer 1 rescue toggles
        enabledToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.Enabled = enabledToggle.Checked,
            enabledToggle.Checked ? "已启用异常窗口守护。" : "已暂停异常窗口守护。");
        autoWakeToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.AutoRescueOnDisplayOrWake = autoWakeToggle.Checked,
            autoWakeToggle.Checked ? "已开启屏幕切换 / 唤醒后三阶段巡检。" : "已关闭屏幕切换 / 唤醒自动巡检。");
        activateToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.RescueOnActivate = activateToggle.Checked,
            activateToggle.Checked ? "已开启窗口激活瞬间零延迟拦截。" : "已关闭激活瞬间拦截。");
        flatBarToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.EnableFlatBarRescue = flatBarToggle.Checked,
            flatBarToggle.Checked ? "已开启浏览器扁条塌陷恢复。" : "已关闭浏览器扁条恢复。");
        gameSilentToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.GameModeSilentProtection = gameSilentToggle.Checked,
            gameSilentToggle.Checked ? "已开启全屏/无边框游戏静默保护。" : "已关闭游戏静默保护。");
        excludeOwnedToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.ExcludeOwnedWindows = excludeOwnedToggle.Checked,
            excludeOwnedToggle.Checked ? "已排除附属弹窗（Owned Windows）。" : "已允许检测附属弹窗。");
        notificationsToggle.CheckedChanged += (_, _) => OnRescueToggleSetting(s => s.ShowRescueNotifications = notificationsToggle.Checked,
            notificationsToggle.Checked ? "已开启自动召回/归位托盘通知。" : "已关闭托盘通知。");

        // Whitelists
        addProcessButton.Click += (_, _) => RunSafe(() =>
        {
            string? input = UiTheme.PromptText(dialogOwner(), "添加忽略进程", "输入进程名（无需 .exe 后缀，例如 WallpaperEngine）", "", 120);
            if (input is null) return;
            AddIgnoredProcess(input);
        });
        removeProcessButton.Click += (_, _) => RunSafe(() =>
        {
            if (ignoredProcessesList.SelectedItem is not string selected) return;
            MutateRescueSettings(s => s.IgnoredProcesses.RemoveAll(p => StringComparer.OrdinalIgnoreCase.Equals(p, selected)),
                $"已移除忽略进程“{selected}”。");
            controller.ScanAll(updateCache: false);
        });
        resetProcessButton.Click += (_, _) => RunSafe(() =>
        {
            MutateRescueSettings(s => s.IgnoredProcesses = WindowRescueSettings.CreateDefaultIgnoredProcesses(),
                "已恢复默认忽略进程白名单。");
            controller.ScanAll(updateCache: false);
        });

        addClassButton.Click += (_, _) => RunSafe(() =>
        {
            string? input = UiTheme.PromptText(dialogOwner(), "添加忽略类名", "输入窗口类名（例如 Shell_TrayWnd）", "", 120);
            if (input is null) return;
            string cls = input.Trim();
            if (cls.Length == 0) return;
            MutateRescueSettings(s =>
            {
                if (!s.IgnoredClasses.Any(c => StringComparer.OrdinalIgnoreCase.Equals(c?.Trim(), cls)))
                    s.IgnoredClasses.Add(cls);
            }, $"已添加忽略类名“{cls}”。");
            controller.ScanAll(updateCache: false);
        });
        removeClassButton.Click += (_, _) => RunSafe(() =>
        {
            if (ignoredClassesList.SelectedItem is not string selected) return;
            MutateRescueSettings(s => s.IgnoredClasses.RemoveAll(c => StringComparer.OrdinalIgnoreCase.Equals(c, selected)),
                $"已移除忽略类名“{selected}”。");
            controller.ScanAll(updateCache: false);
        });
        resetClassButton.Click += (_, _) => RunSafe(() =>
        {
            MutateRescueSettings(s => s.IgnoredClasses = WindowRescueSettings.CreateDefaultIgnoredClasses(),
                "已恢复默认忽略类名白名单。");
            controller.ScanAll(updateCache: false);
        });

        ignoredProcessesList.SelectedIndexChanged += (_, _) => removeProcessButton.Enabled = ignoredProcessesList.SelectedIndex >= 0;
        ignoredClassesList.SelectedIndexChanged += (_, _) => removeClassButton.Enabled = ignoredClassesList.SelectedIndex >= 0;
    }

    private void ApplyDriftThreshold()
    {
        if (!int.TryParse(thresholdInput.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int px)
            || px < WindowPositionGuardSettings.MinDriftThresholdPx || px > WindowPositionGuardSettings.MaxDriftThresholdPx)
        {
            if (thresholdBox is not null) thresholdBox.BorderColor = UiTheme.Danger;
            string err = $"漂移阈值须为 {WindowPositionGuardSettings.MinDriftThresholdPx}–{WindowPositionGuardSettings.MaxDriftThresholdPx} 之间的整数像素。";
            setStatus(err);
            VaultDialog.Show(dialogOwner(), err, "漂移阈值无效", DialogKind.Warning);
            return;
        }
        if (thresholdBox is not null) thresholdBox.BorderColor = thresholdInput.Focused ? UiTheme.Accent : UiTheme.Border;
        RunSafe(() =>
        {
            MutateGuardSettings(g => g.DriftThresholdPx = px, $"已将漂移触发阈值更新为 {px}px。");
            controller.PositionGuard.ScanDrift(stageUntracked: false);
        });
    }

    private void AddIgnoredProcess(string processName)
    {
        string norm = WindowRescueSettings.NormalizeProcessName(processName);
        if (norm.Length == 0) return;
        MutateRescueSettings(s =>
        {
            if (!s.IgnoredProcesses.Any(p => StringComparer.OrdinalIgnoreCase.Equals(WindowRescueSettings.NormalizeProcessName(p), norm)))
                s.IgnoredProcesses.Add(norm);
        }, $"已将进程“{norm}”加入忽略白名单。");
        controller.ScanAll(updateCache: false);
    }

    private void RunSafe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            setStatus("操作未完成：" + ex.Message);
            VaultDialog.Show(dialogOwner(), ex.Message, "窗口守护与防漂移", DialogKind.Warning);
        }
    }

    private void ApplyDraftHotkey(string draft)
    {
        if (!WindowHotkey.TryParse(draft, out WindowHotkey parsed, out string? error))
        {
            string msg = error ?? "快捷键格式无效。";
            hotkeyBadge.Set(msg, UiTheme.Danger);
            setStatus(msg);
            return;
        }
        hotkeyRecorder.SetAppliedHotkey(parsed.Normalized);
        controller.SetHotkeySuspended(false);
        MutateRescueSettings(s => s.Hotkey = parsed.Normalized,
            parsed.IsEmpty ? "已移除全局快捷键。" : $"已应用快捷键设置：{parsed.Normalized}");
        HotkeyState state = controller.CurrentHotkeyState;
        if (state.Status == HotkeyStatus.Conflict)
        {
            setStatus(state.Message);
            VaultDialog.Show(dialogOwner(), state.Message + "\n\n请改用其他组合键，或点击“移除快捷键”。", "快捷键冲突", DialogKind.Warning);
        }
    }

    private void OnRescueToggleSetting(Action<WindowRescueSettings> mutate, string successMessage)
    {
        if (suppressEvents) return;
        RunSafe(() =>
        {
            MutateRescueSettings(mutate, successMessage);
            controller.ScanAll(updateCache: false);
        });
    }

    private void OnGuardToggleSetting(Action<WindowPositionGuardSettings> mutate, string successMessage)
    {
        if (suppressEvents) return;
        RunSafe(() =>
        {
            MutateGuardSettings(mutate, successMessage);
            controller.PositionGuard.ScanDrift(stageUntracked: false);
        });
    }

    private void MutateRescueSettings(Action<WindowRescueSettings> mutate, string successMessage)
    {
        WindowRescueSettings updated = controller.Settings;
        mutate(updated);
        if (saveAndApplyRescueSettings(updated))
            setStatus(successMessage);
        RefreshFromController();
    }

    private void MutateGuardSettings(Action<WindowPositionGuardSettings> mutate, string successMessage)
    {
        WindowPositionGuardSettings updated = controller.PositionGuard.GuardSettings;
        mutate(updated);
        if (saveAndApplyGuardSettings(updated))
            setStatus(successMessage);
        RefreshFromController();
    }

    private void PopulateDriftList()
    {
        nint? selectedHandle = SelectedDriftEvaluation()?.Window.Handle;
        var pg = controller.PositionGuard;
        var all = pg.LastEvaluations.Where(e => e.Status != WindowDriftStatus.Excluded).ToList();
        var visible = onlyDriftedToggle.Checked
            ? all.Where(e => e.Status == WindowDriftStatus.Drifted).ToList()
            : all;

        string topoSummary = WindowPositionEvaluator.FormatMonitorsSummary(pg.LastMonitors);
        driftTopologyHint.Text = pg.HasBaselineForCurrentTopology
            ? $"当前拓扑（{topoSummary}）· 已记忆 {pg.TrackedCount} 窗 · 漂移 {pg.DriftedCount}"
            : $"当前拓扑（{topoSummary}）尚未记录基线，点击上方“记录当前窗口位置”保存";

        populatingLists = true;
        driftList.BeginUpdate();
        try
        {
            driftList.Items.Clear();
            foreach (WindowDriftEvaluation eval in visible)
            {
                string statusText = eval.Status switch
                {
                    WindowDriftStatus.Drifted => "已漂移",
                    WindowDriftStatus.Aligned => "已对齐",
                    WindowDriftStatus.Layer1Anomaly => "异常待召回",
                    _ => "未记忆"
                };
                string proc = string.IsNullOrWhiteSpace(eval.Window.ProcessName) ? $"PID:{eval.Window.ProcessId}" : eval.Window.ProcessName;
                string title = string.IsNullOrWhiteSpace(eval.Window.Title) ? $"({eval.Window.ClassName})" : eval.Window.Title;
                WinRect currentRect = eval.Window.IsIconic ? eval.Window.NormalRect : eval.Window.WindowRect;
                string currentStr = currentRect.Left <= -10000 || currentRect.Top <= -10000
                    ? (eval.Window.IsIconic ? "(-32000) 已最小化" : "(-32000) 坐标死锁")
                    : currentRect.FormatCompact() + (eval.Window.IsZoomed ? " [最大]" : eval.Window.IsIconic ? " [最小]" : "");
                string recordedStr = eval.Baseline is { } b
                    ? b.NormalRect.FormatCompact() + (b.IsMaximized ? " [最大]" : "")
                    : "—";

                var item = new ListViewItem(statusText)
                {
                    Tag = eval,
                    ToolTipText = $"{proc} · {title}\n当前：{currentRect.FormatCompact()}\n基线：{recordedStr}\n状态：{eval.Reason}"
                };
                item.SubItems.Add(proc);
                item.SubItems.Add(title);
                item.SubItems.Add(currentStr);
                item.SubItems.Add(recordedStr);
                item.SubItems.Add(eval.FormatDelta());
                driftList.Items.Add(item);
                if (selectedHandle is { } h && eval.Window.Handle == h) item.Selected = true;
            }
            if (driftList.Items.Count > 0 && driftList.SelectedItems.Count == 0)
                driftList.Items[0].Selected = true;
        }
        finally
        {
            driftList.EndUpdate();
            populatingLists = false;
        }
        UiTheme.FitLastColumn(driftList);
        UpdateDriftActionButtons();
    }

    private void PopulatePresetsList()
    {
        string? prevId = (presetsList.SelectedItem as WindowPositionPreset)?.Id;
        var presets = controller.PositionGuard.Presets;
        presetCountLabel.Text = $"{presets.Count} 份";

        presetsList.BeginUpdate();
        presetsList.Items.Clear();
        foreach (WindowPositionPreset preset in presets)
            presetsList.Items.Add(preset);
        if (presets.Count > 0)
        {
            int idx = prevId is not null ? presets.ToList().FindIndex(p => p.Id == prevId) : 0;
            presetsList.SelectedIndex = Math.Max(0, idx);
        }
        presetsList.EndUpdate();
        UpdatePresetActionButtons();
    }

    private void DrawPresetItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= presetsList.Items.Count || presetsList.Items[e.Index] is not WindowPositionPreset preset)
            return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        Color bg = selected ? UiTheme.Blend(UiTheme.Card, UiTheme.Accent, 0.22F) : UiTheme.Card;
        using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.Bounds);

        int padX = UiTheme.ScaleLogical(this, 8);
        int topPad = UiTheme.ScaleLogical(this, 4);
        int titleH = UiTheme.ScaleLogical(this, 19);
        int metaH = UiTheme.ScaleLogical(this, 17);
        var titleRect = new Rectangle(e.Bounds.X + padX, e.Bounds.Y + topPad, e.Bounds.Width - padX * 2, titleH);
        var metaRect = new Rectangle(e.Bounds.X + padX, e.Bounds.Y + topPad + titleH, e.Bounds.Width - padX * 2, metaH);
        TextRenderer.DrawText(e.Graphics, preset.Name, UiTheme.BodyBold, titleRect, UiTheme.Text,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);

        string currentTopo = controller.PositionGuard.CurrentTopologyKey;
        bool topoMatches = string.IsNullOrEmpty(currentTopo) || StringComparer.Ordinal.Equals(preset.TopologyKey, currentTopo);
        string metaPrefix = $"{preset.Windows.Count} 窗 · {preset.Monitors.Count} 屏 · ";
        string topoTag = topoMatches ? "当前拓扑匹配" : "需跨屏适配";
        var prefixSize = TextRenderer.MeasureText(e.Graphics, metaPrefix, UiTheme.Small, new Size(int.MaxValue, metaH), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(e.Graphics, metaPrefix, UiTheme.Small, metaRect, UiTheme.TextMuted,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        var tagRect = new Rectangle(metaRect.X + prefixSize.Width, metaRect.Y, Math.Max(10, metaRect.Width - prefixSize.Width), metaRect.Height);
        TextRenderer.DrawText(e.Graphics, topoTag, UiTheme.SmallBold, tagRect, topoMatches ? UiTheme.Accent : UiTheme.Amber,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    private void PopulateWindowsList()
    {
        nint? selectedHandle = SelectedEvaluation()?.Window.Handle;
        var all = controller.LastEvaluations;
        var visible = onlyAnomaliesToggle.Checked
            ? all.Where(e => e.Anomaly != WindowAnomalyKind.None).ToList()
            : all.ToList();

        windowCountHint.Text = onlyAnomaliesToggle.Checked
            ? $"当前显示 {visible.Count} 个异常窗口 / 共监测 {all.Count} 个窗口"
            : $"当前显示全部 {visible.Count} 个监测窗口（含正常与已排除窗口）";

        populatingLists = true;
        windowsList.BeginUpdate();
        try
        {
            windowsList.Items.Clear();
            foreach (WindowEvaluation eval in visible)
            {
                string statusText = eval.Anomaly != WindowAnomalyKind.None
                    ? WindowRescueEvaluator.AnomalyDisplayName(eval.Anomaly)
                    : eval.Eligible ? "正常可见" : "已保护/排除";
                string proc = string.IsNullOrWhiteSpace(eval.Window.ProcessName) ? $"PID:{eval.Window.ProcessId}" : eval.Window.ProcessName;
                string title = string.IsNullOrWhiteSpace(eval.Window.Title) ? $"({eval.Window.ClassName})" : eval.Window.Title;

                var item = new ListViewItem(statusText)
                {
                    Tag = eval,
                    ToolTipText = $"{proc} · {title}\n当前：{eval.Window.WindowRect.FormatCompact()}\nNormal：{eval.Window.NormalRect.FormatCompact()}\n判定：{eval.Reason}"
                };
                item.SubItems.Add(proc);
                item.SubItems.Add(title);
                item.SubItems.Add(eval.Window.WindowRect.FormatCompact());
                item.SubItems.Add(eval.Window.NormalRect.FormatCompact());
                item.SubItems.Add(eval.Reason);
                windowsList.Items.Add(item);
                if (selectedHandle is { } h && eval.Window.Handle == h) item.Selected = true;
            }
            if (windowsList.Items.Count > 0 && windowsList.SelectedItems.Count == 0)
                windowsList.Items[0].Selected = true;
        }
        finally
        {
            windowsList.EndUpdate();
            populatingLists = false;
        }
        UiTheme.FitLastColumn(windowsList);
        UpdateWindowActionButtons();
    }

    private void PopulateHistoryList()
    {
        populatingLists = true;
        historyList.BeginUpdate();
        try
        {
            historyList.Items.Clear();
            foreach (WindowRescueRecord rec in controller.History)
            {
                string coords = rec.AfterRect.IsEmpty
                    ? rec.BeforeRect.FormatCompact() + " → 未移动"
                    : $"{rec.BeforeRect.FormatCompact()} → {rec.AfterRect.FormatCompact()}";
                string outcomeText = WindowRescueEvaluator.OutcomeDisplayName(rec.Outcome);
                string detailCol = string.IsNullOrWhiteSpace(rec.Details) ? outcomeText : $"{outcomeText} · {rec.Details}";

                var item = new ListViewItem(rec.Timestamp.LocalDateTime.ToString("MM-dd HH:mm:ss"))
                {
                    Tag = rec,
                    ToolTipText = $"{rec.Trigger} | {rec.ProcessName} · {rec.Title}\n{coords}\n{detailCol}"
                };
                item.SubItems.Add(rec.Trigger);
                item.SubItems.Add($"{rec.ProcessName} · {rec.Title}");
                item.SubItems.Add(WindowRescueEvaluator.AnomalyDisplayName(rec.Anomaly));
                item.SubItems.Add(coords);
                item.SubItems.Add(detailCol);
                historyList.Items.Add(item);
            }
        }
        finally
        {
            historyList.EndUpdate();
            populatingLists = false;
        }
        UiTheme.FitLastColumn(historyList);
        clearHistoryButton.Enabled = controller.History.Count > 0;
    }

    private void PopulateSettingsControls(WindowRescueSettings rescue, WindowPositionGuardSettings guard)
    {
        suppressEvents = true;
        try
        {
            bool baselineLocked = guard.LockBaseline || !guard.AutoTrackUserMoves;
            lockBaselineToggle.Checked = baselineLocked;
            posEnabledToggle.Checked = guard.Enabled;
            posAutoWakeToggle.Checked = guard.AutoRestoreOnWakeOrDisplayChange;
            posLockBaselineToggle.Checked = baselineLocked;
            posSyncSizeToggle.Checked = guard.RestoreSizeAndMaximized;
            posMinNormalToggle.Checked = guard.RestoreMinimizedNormalRect;
            if (!thresholdInput.Focused)
                thresholdInput.Text = guard.DriftThresholdPx.ToString(CultureInfo.InvariantCulture);

            enabledToggle.Checked = rescue.Enabled;
            autoWakeToggle.Checked = rescue.AutoRescueOnDisplayOrWake;
            activateToggle.Checked = rescue.RescueOnActivate;
            flatBarToggle.Checked = rescue.EnableFlatBarRescue;
            gameSilentToggle.Checked = rescue.GameModeSilentProtection;
            excludeOwnedToggle.Checked = rescue.ExcludeOwnedWindows;
            notificationsToggle.Checked = rescue.ShowRescueNotifications;

            SyncListBox(ignoredProcessesList, rescue.IgnoredProcesses);
            SyncListBox(ignoredClassesList, rescue.IgnoredClasses);
            processCountLabel.Text = $"{rescue.IgnoredProcesses.Count} 项";
            classCountLabel.Text = $"{rescue.IgnoredClasses.Count} 项";
            removeProcessButton.Enabled = ignoredProcessesList.SelectedIndex >= 0;
            removeClassButton.Enabled = ignoredClassesList.SelectedIndex >= 0;
        }
        finally { suppressEvents = false; }
    }

    private static void SyncListBox(ListBox box, IReadOnlyList<string> items)
    {
        if (box.Items.Count == items.Count)
        {
            bool identical = true;
            for (int i = 0; i < items.Count; i++)
            {
                if (!StringComparer.Ordinal.Equals(box.Items[i]?.ToString(), items[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }
        string? prev = box.SelectedItem as string;
        box.BeginUpdate();
        box.Items.Clear();
        foreach (string item in items) box.Items.Add(item);
        if (prev is not null)
        {
            int idx = box.Items.IndexOf(prev);
            if (idx >= 0) box.SelectedIndex = idx;
        }
        box.EndUpdate();
    }

    private WindowDriftEvaluation? SelectedDriftEvaluation() =>
        driftList.SelectedItems.Count > 0 ? driftList.SelectedItems[0].Tag as WindowDriftEvaluation : null;

    private WindowEvaluation? SelectedEvaluation() =>
        windowsList.SelectedItems.Count > 0 ? windowsList.SelectedItems[0].Tag as WindowEvaluation : null;

    private void UpdateDriftActionButtons()
    {
        WindowDriftEvaluation? eval = SelectedDriftEvaluation();
        restoreSelectedDriftButton.Enabled = eval is { Status: WindowDriftStatus.Drifted };
        updateSelectedBaselineButton.Enabled = eval is not null && eval.Status is not (WindowDriftStatus.Excluded or WindowDriftStatus.Layer1Anomaly);
        ignoreDriftProcessButton.Enabled = eval is not null && !string.IsNullOrWhiteSpace(eval.Window.ProcessName);
    }

    private void UpdatePresetActionButtons()
    {
        bool hasSel = presetsList.SelectedItem is WindowPositionPreset;
        restorePresetButton.Enabled = hasSel;
        renamePresetButton.Enabled = hasSel;
        deletePresetButton.Enabled = hasSel;
    }

    private void UpdateWindowActionButtons()
    {
        WindowEvaluation? eval = SelectedEvaluation();
        rescueSelectedButton.Enabled = eval is { Anomaly: not WindowAnomalyKind.None };
        ignoreProcessButton.Enabled = eval is not null && !string.IsNullOrWhiteSpace(eval.Window.ProcessName);
        ignoreClassButton.Enabled = eval is not null && !string.IsNullOrWhiteSpace(eval.Window.ClassName);
    }

    private enum ListMode { Drift, Anomaly, History }

    /// <summary>Single-pass owner-drawn dark ListView (no duplicate DrawSubItem paint).</summary>
    private static ListView CreateRescueListView(ListMode mode, params (string Title, int Width)[] columns)
    {
        var view = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            ShowItemToolTips = true,
            BorderStyle = BorderStyle.None,
            BackColor = UiTheme.Card,
            ForeColor = UiTheme.Text,
            Font = UiTheme.Body,
            OwnerDraw = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        foreach (var column in columns) view.Columns.Add(column.Title, column.Width);
        view.DrawColumnHeader += (_, e) =>
        {
            using (var fill = new SolidBrush(UiTheme.Surface)) e.Graphics.FillRectangle(fill, e.Bounds);
            var textBounds = Rectangle.Inflate(e.Bounds, -8, 0);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", UiTheme.SmallBold, textBounds, UiTheme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            using var line = new Pen(UiTheme.Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        };
        view.DrawItem += (_, e) => e.DrawDefault = false;
        view.DrawSubItem += (_, e) =>
        {
            if (e.Item is null) return;
            var bounds = e.Bounds;
            if (e.ColumnIndex == 0 && view.Columns.Count > 0)
                bounds = new Rectangle(bounds.X, bounds.Y, view.Columns[0].Width, bounds.Height);
            Color bg = e.Item.Selected ? UiTheme.Blend(UiTheme.Card, UiTheme.Accent, 0.22F)
                : e.ItemIndex % 2 == 0 ? UiTheme.Card : UiTheme.Blend(UiTheme.Card, UiTheme.Surface, 0.45F);
            using (var fill = new SolidBrush(bg)) e.Graphics.FillRectangle(fill, bounds);

            Color fg;
            Font font;
            if (mode == ListMode.History)
            {
                fg = e.ColumnIndex == 5 ? ResolveRowStatusColor(e.Item.Tag)
                    : e.ColumnIndex == 2 ? UiTheme.Text
                    : UiTheme.TextMuted;
                font = e.ColumnIndex == 5 ? UiTheme.SmallBold
                    : e.ColumnIndex is 0 or 4 ? UiTheme.Mono
                    : UiTheme.Body;
            }
            else if (mode == ListMode.Drift)
            {
                fg = e.ColumnIndex == 0 ? ResolveRowStatusColor(e.Item.Tag)
                    : e.ColumnIndex == 5 && e.Item.Tag is WindowDriftEvaluation { Status: WindowDriftStatus.Drifted } ? UiTheme.Amber
                    : e.ColumnIndex is 1 or 2 ? UiTheme.Text
                    : UiTheme.TextMuted;
                font = e.ColumnIndex == 0 ? UiTheme.SmallBold
                    : e.ColumnIndex is 3 or 4 or 5 ? UiTheme.Mono
                    : UiTheme.Body;
            }
            else
            {
                fg = e.ColumnIndex == 0 ? ResolveRowStatusColor(e.Item.Tag)
                    : e.ColumnIndex is 1 or 2 ? UiTheme.Text
                    : UiTheme.TextMuted;
                font = e.ColumnIndex == 0 ? UiTheme.SmallBold
                    : e.ColumnIndex is 3 or 4 ? UiTheme.Mono
                    : UiTheme.Body;
            }
            var textBounds = Rectangle.Inflate(bounds, -8, 0);
            TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? "", font, textBounds, fg,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        };
        view.HandleCreated += (_, _) =>
        {
            UiTheme.SetNativeTheme(view.Handle, "DarkMode_Explorer");
            IntPtr header = SendMessage(view.Handle, 0x101F /* LVM_GETHEADER */, IntPtr.Zero, IntPtr.Zero);
            if (header != IntPtr.Zero) UiTheme.SetNativeTheme(header, "DarkMode_ItemsView");
        };
        view.Resize += (_, _) => UiTheme.FitLastColumn(view);
        view.VisibleChanged += (_, _) => { if (view.Visible) UiTheme.FitLastColumn(view); };
        return view;
    }

    private static Color ResolveRowStatusColor(object? tag) => tag switch
    {
        WindowDriftEvaluation drift => drift.Status switch
        {
            WindowDriftStatus.Drifted => UiTheme.Amber,
            WindowDriftStatus.Layer1Anomaly => UiTheme.Danger,
            WindowDriftStatus.Aligned => UiTheme.Accent,
            _ => UiTheme.TextMuted
        },
        WindowEvaluation eval => eval.Anomaly switch
        {
            WindowAnomalyKind.DeadlockMinus32000 => UiTheme.Danger,
            WindowAnomalyKind.OffscreenNoVisibleArea => UiTheme.Amber,
            WindowAnomalyKind.FlatBarCollapsed => UiTheme.Amber,
            _ => eval.Eligible ? UiTheme.Accent : UiTheme.TextDim
        },
        WindowRescueRecord rec => rec.Outcome switch
        {
            WindowRescueOutcome.Rescued => UiTheme.Accent,
            WindowRescueOutcome.AccessDeniedUipi or WindowRescueOutcome.HungWindow or WindowRescueOutcome.SkippedGameMode => UiTheme.Amber,
            WindowRescueOutcome.Failed or WindowRescueOutcome.VerificationFailed => UiTheme.Danger,
            _ => UiTheme.TextMuted
        },
        _ => UiTheme.Text
    };

    private static ListBox CreateDarkListBox()
    {
        var box = new ListBox
        {
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false,
            BackColor = UiTheme.Card, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 26
        };
        box.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= box.Items.Count) return;
            if (box.Items[e.Index] is WindowPositionPreset) return; // Presets have custom two-line DrawPresetItem
            bool selected = (e.State & DrawItemState.Selected) != 0;
            Color bg = selected ? UiTheme.Blend(UiTheme.Card, UiTheme.Accent, 0.24F) : UiTheme.Card;
            using (var brush = new SolidBrush(bg)) e.Graphics.FillRectangle(brush, e.Bounds);
            string text = box.Items[e.Index]?.ToString() ?? "";
            var rect = Rectangle.Inflate(e.Bounds, -8, 0);
            TextRenderer.DrawText(e.Graphics, text, UiTheme.Body, rect, selected ? UiTheme.Text : UiTheme.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        };
        UiTheme.UseDarkScrollbars(box);
        return box;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            panelTips.Dispose();
            rowHeightList.Dispose();
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>Rounded capsule status badge.</summary>
    private sealed class StatusPill : Control
    {
        private Color pillColor;

        public StatusPill(string text, Color color)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            Font = UiTheme.SmallBold;
            AutoSize = true;
            Text = text;
            pillColor = color;
        }

        public void Set(string text, Color color)
        {
            if (StringComparer.Ordinal.Equals(Text, text) && pillColor == color) return;
            Text = text;
            pillColor = color;
            Parent?.PerformLayout();
            Invalidate();
        }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var measured = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            return new Size(measured.Width + UiTheme.ScaleLogical(this, 22), UiTheme.ScaleLogical(this, 24));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 4 || Height <= 4) return;
            Color parent = Parent?.BackColor ?? UiTheme.Card;
            e.Graphics.Clear(parent);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new RectangleF(0.5F, 0.5F, Width - 1.5F, Height - 1.5F);
            using var path = UiTheme.RoundedRect(bounds, Height / 2F);
            using (var fill = new SolidBrush(UiTheme.Blend(parent, pillColor, 0.16F))) e.Graphics.FillPath(fill, path);
            using (var pen = new Pen(UiTheme.Blend(parent, pillColor, 0.45F))) e.Graphics.DrawPath(pen, path);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, pillColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>
    /// Dark interactive hotkey capture box. Disables IME, intercepts Alt/Tab/F10 via ProcessCmdKey,
    /// captures PrintScreen on KeyUp, tracks unapplied drafts, and suspends live hotkey while recording.
    /// </summary>
    private sealed class HotkeyRecorder : Control
    {
        private const int VkLWin = 0x5B;
        private const int VkRWin = 0x5C;

        private string draftHotkey = "";
        private string beforeRecording = "";
        private bool recording;
        private bool hasUnappliedDraft;

        public event EventHandler? DraftChanged;
        public event EventHandler? RecordingCancelled;
        public event Action<bool>? RecordingStateChanged;
        public event Action<string>? ValidationError;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string DraftHotkey => draftHotkey;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool IsRecording => recording;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool HasUnappliedDraft => hasUnappliedDraft;

        public HotkeyRecorder()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            Font = UiTheme.Mono;
            ImeMode = ImeMode.Disable;
        }

        public void SetAppliedHotkey(string value)
        {
            string normalized = value ?? "";
            if (!recording && !hasUnappliedDraft && StringComparer.Ordinal.Equals(draftHotkey, normalized)) return;
            bool wasRecording = recording;
            draftHotkey = normalized;
            recording = false;
            hasUnappliedDraft = false;
            if (wasRecording) RecordingStateChanged?.Invoke(false);
            Invalidate();
        }

        protected override void OnClick(EventArgs e)
        {
            Focus();
            StartRecording();
            base.OnClick(e);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            if (recording) CancelRecording();
            base.OnLostFocus(e);
        }

        protected override bool IsInputKey(Keys keyData) => recording || base.IsInputKey(keyData);

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (recording)
            {
                HandleCapturedKey(keyData);
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (!recording)
            {
                if (e.KeyCode is Keys.Enter or Keys.Space)
                {
                    StartRecording();
                    e.Handled = e.SuppressKeyPress = true;
                }
                base.OnKeyDown(e);
                return;
            }
            e.Handled = e.SuppressKeyPress = true;
            HandleCapturedKey(e.KeyData);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (recording && e.KeyCode == Keys.Snapshot)
            {
                e.Handled = true;
                HandleCapturedKey(e.KeyData);
                return;
            }
            base.OnKeyUp(e);
        }

        private void HandleCapturedKey(Keys keyData)
        {
            Keys keyCode = keyData & Keys.KeyCode;
            bool ctrl = (keyData & Keys.Control) != 0;
            bool alt = (keyData & Keys.Alt) != 0;
            bool shift = (keyData & Keys.Shift) != 0;
            bool winPressed = (GetAsyncKeyState(VkLWin) & 0x8000) != 0 || (GetAsyncKeyState(VkRWin) & 0x8000) != 0;
            bool hasMod = ctrl || alt || shift || winPressed;

            if (keyCode == Keys.Escape && !hasMod)
            {
                CancelRecording();
                return;
            }

            if ((keyCode is Keys.Back or Keys.Delete) && !hasMod)
            {
                draftHotkey = "";
                hasUnappliedDraft = true;
                StopRecording();
                DraftChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (WindowHotkey.TryFromWinFormsKey(keyCode, ctrl, alt, shift, winPressed, out WindowHotkey parsed, out string? error))
            {
                draftHotkey = parsed.Normalized;
                hasUnappliedDraft = true;
                StopRecording();
                DraftChanged?.Invoke(this, EventArgs.Empty);
            }
            else if (!string.IsNullOrEmpty(error)
                && keyCode is not (Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
                    or Keys.Menu or Keys.LMenu or Keys.RMenu
                    or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
                    or Keys.LWin or Keys.RWin or Keys.None))
            {
                ValidationError?.Invoke(error);
            }
        }

        private void StartRecording()
        {
            if (recording) return;
            beforeRecording = draftHotkey;
            recording = true;
            RecordingStateChanged?.Invoke(true);
            Invalidate();
        }

        private void StopRecording()
        {
            if (!recording) return;
            recording = false;
            RecordingStateChanged?.Invoke(false);
            Invalidate();
        }

        private void CancelRecording()
        {
            draftHotkey = beforeRecording;
            recording = false;
            RecordingStateChanged?.Invoke(false);
            RecordingCancelled?.Invoke(this, EventArgs.Empty);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 4 || Height <= 4) return;
            Color parent = Parent?.BackColor ?? UiTheme.Card;
            e.Graphics.Clear(parent);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new RectangleF(0.5F, 0.5F, Width - 1.5F, Height - 1.5F);
            using var path = UiTheme.RoundedRect(bounds, LogicalToDeviceUnits(8));
            Color fillCol = recording ? UiTheme.Blend(UiTheme.Surface, UiTheme.Accent, 0.14F) : UiTheme.Surface;
            Color borderCol = recording || Focused ? UiTheme.Accent : hasUnappliedDraft ? UiTheme.Sky : UiTheme.Border;
            using (var fill = new SolidBrush(fillCol)) e.Graphics.FillPath(fill, path);
            using (var pen = new Pen(borderCol, recording ? 1.5F : 1F)) e.Graphics.DrawPath(pen, path);

            string display = recording
                ? "请按下组合键… (Esc 取消)"
                : string.IsNullOrEmpty(draftHotkey) ? "点击录制快捷键（当前未设置）" : draftHotkey;
            Color textCol = recording ? UiTheme.AccentHover : string.IsNullOrEmpty(draftHotkey) ? UiTheme.TextDim : UiTheme.Text;
            Font font = recording || string.IsNullOrEmpty(draftHotkey) ? UiTheme.Small : UiTheme.Mono;
            var textRect = Rectangle.Inflate(ClientRectangle, -LogicalToDeviceUnits(10), 0);
            TextRenderer.DrawText(e.Graphics, display, font, textRect, textCol,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
    }
}
