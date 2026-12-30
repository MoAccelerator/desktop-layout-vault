using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>Independent text runs keep healthy counts and shortcuts neutral when another run raises an alert.</summary>
internal sealed class GuardSummary : FlowLayoutPanel
{
    private readonly Label[] parts;
    private ((string, Color) First, (string, Color)? Second, (string, Color)? Third) last;

    internal GuardSummary(Font font)
    {
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Margin = Padding.Empty;
        parts = new Label[5];
        for (int i = 0; i < parts.Length; i++)
        {
            var label = UiTheme.MakeLabel(i % 2 == 0 ? "" : "·", font, UiTheme.TextMuted);
            label.Click += (_, e) => OnClick(e);
            parts[i] = label;
            Controls.Add(label);
        }
    }

    internal static (string, Color) Drift(int count) => ($"漂移 {count}", count > 0 ? UiTheme.Amber : UiTheme.TextMuted);
    internal static (string, Color) Anomalies(int count) => ($"异常 {count}", count > 0 ? UiTheme.Danger : UiTheme.TextMuted);

    internal void Set((string, Color) first, (string, Color)? second = null, (string, Color)? third = null)
    {
        if (last == (first, second, third)) return;
        last = (first, second, third);
        SuspendLayout();
        try
        {
            (parts[0].Text, parts[0].ForeColor) = first;
            parts[1].Visible = parts[2].Visible = second.HasValue;
            if (second.HasValue) (parts[2].Text, parts[2].ForeColor) = second.Value;
            parts[3].Visible = parts[4].Visible = third.HasValue;
            if (third.HasValue) (parts[4].Text, parts[4].ForeColor) = third.Value;
        }
        finally { ResumeLayout(); }
    }
}

/// <summary>
/// Dark Cyber-Teal unified control panel for Layer 2 (Window Drift Guard & Presets) and Layer 1 (Anomaly Rescue).
/// Uses UiTheme cached fonts exclusively (zero local Font allocations) and scales cleanly across DPI levels.
/// </summary>
internal sealed class WindowRescuePanel : UserControl
{
    private const int RowHeight = 54;
    private const string BaselineHint = "锁定后暂停学习手动拖动，唤醒时按基线还原。仍可手动记录和更新位置。";
    private const string BaselineNote = "唤醒时还原手动改动";

    private readonly WindowRescueController controller;
    private readonly Func<WindowRescueSettings, bool> saveAndApplyRescueSettings;
    private readonly Func<WindowPositionGuardSettings, bool> saveAndApplyGuardSettings;
    private readonly Action<string> setStatus;
    private readonly Func<IWin32Window?> dialogOwner;

    // Top control card
    private readonly StatusPill guardBadge = new("运行中", UiTheme.Accent);
    private readonly GuardSummary summaryLabel = new(UiTheme.Body);
    private readonly VaultButton scanButton = new("立即扫描");
    private readonly VaultButton captureBaselineButton = new("记录当前窗口位置", icon: VaultCommand.Capture);
    private readonly VaultButton restoreAllButton = new("一键归位与召回", ButtonKind.Primary, VaultCommand.Restore);
    private readonly VaultButton undoRestoreButton = new("撤回上次归位", ButtonKind.Subtle, VaultCommand.Undo);

    private readonly HotkeyRecorder hotkeyRecorder = new();
    private readonly VaultButton applyHotkeyButton = new("应用快捷键");
    private readonly VaultButton removeHotkeyButton = new("移除快捷键", ButtonKind.Subtle);
    private readonly StatusPill hotkeyBadge = new("未设置快捷键", UiTheme.TextMuted);

    private readonly DarkTabs tabs = new() { Dock = DockStyle.Fill };

    // Tab 0: Window drift guard & presets
    private readonly ToggleSwitch onlyDriftedToggle = new("仅显示已漂移");
    private readonly ToggleSwitch lockBaselineToggle = new("锁定基线");
    private readonly Label driftTopologyHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextMuted);
    private readonly RescueListView driftList;
    private readonly VaultButton restoreSelectedDriftButton = new("归位选中窗口", ButtonKind.Primary);
    private readonly VaultButton updateSelectedBaselineButton = new("更新选中基线");
    private readonly VaultButton ignoreDriftProcessButton = new("忽略此进程");

    private readonly Label presetCountLabel = UiTheme.MakeLabel("", UiTheme.SmallBold, UiTheme.Accent);
    private readonly ListBox presetsList = CreateDarkListBox();
    private readonly VaultButton savePresetButton = new("保存为预设");
    private readonly VaultButton restorePresetButton = new("恢复预设", ButtonKind.Primary);
    private readonly VaultButton renamePresetButton = new("重命名");
    private readonly VaultButton deletePresetButton = new("删除", ButtonKind.Danger);

    // Tab 1: Anomaly monitoring (v1.4.0 preserved)
    private readonly ToggleSwitch onlyAnomaliesToggle = new("仅显示异常窗口") { Checked = true };
    private readonly Label windowCountHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextMuted);
    private readonly RescueListView windowsList;
    private readonly VaultButton rescueSelectedButton = new("召回选中窗口", ButtonKind.Primary);
    private readonly VaultButton ignoreProcessButton = new("忽略此进程");
    private readonly VaultButton ignoreClassButton = new("忽略此类名");

    // Tab 2: Unified recovery history
    private readonly RescueListView historyList;
    private readonly VaultButton clearHistoryButton = new("清空日志", ButtonKind.Danger);

    // Tab 3: Settings & whitelists (Layer 2 + Layer 1 toggles + threshold)
    private readonly ToggleSwitch posEnabledToggle = new("启用窗口防漂移");
    private readonly ToggleSwitch posAutoWakeToggle = new("唤醒或切屏后自动归位");
    private readonly ToggleSwitch posLockBaselineToggle = new("锁定基线");
    private readonly ToggleSwitch posSyncSizeToggle = new("恢复尺寸与最大化状态");
    private readonly ToggleSwitch posMinNormalToggle = new("静默修复最小化窗口");
    private readonly TextBox thresholdInput = new()
    {
        Text = "8", MaxLength = 4, BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface,
        ForeColor = UiTheme.Text, Font = UiTheme.Mono, TextAlign = HorizontalAlignment.Center, Dock = DockStyle.Fill
    };
    private RoundedPanel? thresholdBox;
    private readonly VaultButton applyThresholdButton = new("应用");

    private readonly ToggleSwitch enabledToggle = new("启用异常窗口守护");
    private readonly ToggleSwitch autoWakeToggle = new("唤醒或切屏后自动巡检");
    private readonly ToggleSwitch activateToggle = new("激活或还原窗口时检查");
    private readonly ToggleSwitch flatBarToggle = new("修复浏览器扁条");
    private readonly ToggleSwitch gameSilentToggle = new("全屏游戏时静默");
    private readonly ToggleSwitch excludeOwnedToggle = new("排除附属弹窗");
    private readonly ToggleSwitch notificationsToggle = new("自动恢复后显示通知");

    private readonly Label processCountLabel = UiTheme.MakeLabel("", UiTheme.SmallBold, UiTheme.Accent);
    private readonly ListBox ignoredProcessesList = CreateDarkListBox();
    private readonly VaultButton addProcessButton = new("添加");
    private readonly VaultButton removeProcessButton = new("移除");
    private readonly VaultButton resetProcessButton = new("恢复默认", ButtonKind.Subtle);

    private readonly Label classCountLabel = UiTheme.MakeLabel("", UiTheme.SmallBold, UiTheme.Accent);
    private readonly ListBox ignoredClassesList = CreateDarkListBox();
    private readonly VaultButton addClassButton = new("添加");
    private readonly VaultButton removeClassButton = new("移除");
    private readonly VaultButton resetClassButton = new("恢复默认", ButtonKind.Subtle);

    private readonly ImageList rowHeightList = new() { ImageSize = new Size(1, RowHeight) };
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
        // The containing ChromeForm owns the 96-DPI design baseline, including hidden tabs.
        AutoScaleMode = AutoScaleMode.Inherit;
        BackColor = UiTheme.Background;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;

        driftList = new RescueListView(
            ListMode.Drift,
            ("状态", 14),
            ("进程与窗口标题", 34),
            ("当前位置与尺寸", 18),
            ("基线位置与尺寸", 18),
            ("偏移量 (px)", 16));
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

        windowsList = new RescueListView(
            ListMode.Anomaly,
            ("状态", 14),
            ("进程与窗口标题", 25),
            ("当前位置与尺寸", 15),
            ("还原位置与尺寸", 15),
            ("判定原因", 31));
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

        historyList = new RescueListView(
            ListMode.History,
            ("时间", 9),
            ("触发方式", 15),
            ("进程与窗口标题", 17),
            ("异常类型", 14),
            ("恢复前后的位置与尺寸", 21),
            ("结果与详情", 24));
        historyList.SmallImageList = rowHeightList;
        historyList.SelectedIndexChanged += (_, _) =>
        {
            if (populatingLists) return;
            if (historyList.SelectedItems.Count > 0 && historyList.SelectedItems[0].Tag is WindowRescueRecord rec)
            {
                string full = $"{rec.Timestamp.LocalDateTime:MM-dd HH:mm:ss} | {rec.ProcessName}（{WindowRescueEvaluator.AnomalyDisplayName(rec.Anomaly)}）| {OutcomeText(rec)}：{rec.Details}";
                setStatus(full);
            }
        };

        BuildLayout();
        ShowFullItemNames(presetsList);
        ShowFullItemNames(ignoredProcessesList);
        ShowFullItemNames(ignoredClassesList);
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
        int rowHeight = UiTheme.ScaleLogical(this, RowHeight);
        if (rowHeightList.ImageSize.Height != rowHeight)
            rowHeightList.ImageSize = new Size(1, rowHeight);

        FitWhitelistRows(ignoredProcessesList);
        FitWhitelistRows(ignoredClassesList);
        presetsList.ItemHeight = UiTheme.ScaleLogical(this, RowHeight);
        driftList.FitColumns();
        windowsList.FitColumns();
        historyList.FitColumns();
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
            guardBadge.Set("已暂停", UiTheme.TextMuted);
        }
        else if (controller.PositionGuard.IsDisplayOffOrLocked)
        {
            guardBadge.Set("息屏或锁屏中", UiTheme.Sky);
        }
        else if (controller.IsGameModeActive)
        {
            guardBadge.Set("游戏静默保护中", UiTheme.Violet);
        }
        else
        {
            guardBadge.Set(guard.Enabled && rescue.Enabled ? "运行中" :
                guard.Enabled ? "仅防漂移" : "仅异常守护", UiTheme.Accent);
        }

        if (controller.PositionGuard.IsDisplayOffOrLocked && anyEnabled)
            summaryLabel.Set(("已暂停学习窗口位置", UiTheme.TextMuted));
        else
            summaryLabel.Set(($"已记忆 {tracked} 个窗口", UiTheme.TextMuted),
                GuardSummary.Drift(drifted), GuardSummary.Anomalies(anomalies));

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
        tabs.SetTitle(2, controller.History.Count > 0 ? $"历史记录 ({controller.History.Count})" : "历史记录");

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
        if (hotkeyRecorder.HasUnappliedDraft)
        {
            SetHotkeyBadge(string.IsNullOrEmpty(hotkeyRecorder.DraftHotkey) ? "待应用 · 移除快捷键" : "待应用",
                UiTheme.Sky, "点击“应用快捷键”使更改生效。");
            return;
        }
        var (caption, color) = hk.Status switch
        {
            HotkeyStatus.Registered => ("已启用", UiTheme.Accent),
            HotkeyStatus.Conflict => ("已被其他程序占用", UiTheme.Amber),
            HotkeyStatus.Invalid => ("快捷键无效", UiTheme.Danger),
            HotkeyStatus.Error => ("注册失败", UiTheme.Danger),
            _ => (hk.Message, UiTheme.TextMuted)
        };
        SetHotkeyBadge(caption, color, hk.Message);
    }

    private void SetHotkeyBadge(string caption, Color color, string detail)
    {
        hotkeyBadge.Set(caption, color);
        if (panelTips.GetToolTip(hotkeyBadge) != detail) panelTips.SetToolTip(hotkeyBadge, detail);
    }

    private void UpdateHotkeyButtons(string savedHotkey, HotkeyState hk)
    {
        removeHotkeyButton.Enabled = !string.IsNullOrEmpty(savedHotkey) || !string.IsNullOrEmpty(hotkeyRecorder.DraftHotkey);
        applyHotkeyButton.Enabled = hotkeyRecorder.HasUnappliedDraft
            || !StringComparer.OrdinalIgnoreCase.Equals(hotkeyRecorder.DraftHotkey, savedHotkey)
            || hk.Status is HotkeyStatus.Conflict or HotkeyStatus.Error;
    }

    // A single flexible row keeps the list viewport independent of header and button heights.
    private static TableLayoutPanel Stack(Color color, int rows, int stretchRow)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows, Margin = Padding.Empty,
            BackColor = color, AutoSize = stretchRow < 0
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int row = 0; row < rows; row++)
            grid.RowStyles.Add(row == stretchRow ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        return grid;
    }

    private static FlowLayoutPanel Inline(Color color, params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Left,
            BackColor = color, Margin = Padding.Empty
        };
        foreach (var control in controls)
        {
            control.Anchor = AnchorStyles.Left;
            control.Margin = row.Controls.Count == 0 ? Padding.Empty : new Padding(8, 0, 0, 0);
            row.Controls.Add(control);
        }
        return row;
    }

    private static Control Bar(Color color, Control left, Control right, Padding margin)
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1,
            BackColor = color, Margin = margin
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Anchor = AnchorStyles.Left;
        left.Margin = Padding.Empty;
        right.Anchor = AnchorStyles.Right;
        right.Margin = new Padding(10, 0, 0, 0);
        bar.Controls.Add(left, 0, 0);
        bar.Controls.Add(right, 1, 0);
        return bar;
    }

    private void BuildLayout()
    {
        var root = Stack(UiTheme.Background, 2, 1);
        root.Controls.Add(BuildControlCard(), 0, 0);

        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, Margin = new Padding(0, 12, 0, 0), Padding = new Padding(16, 10, 16, 14)
        };
        tabs.AddPage("窗口防漂移与预设", BuildDriftTab());
        tabs.AddPage("异常窗口监测", BuildWindowsTab());
        tabs.AddPage("历史记录", BuildHistoryTab());
        tabs.AddPage("守护设置与白名单", BuildSettingsTab());
        card.Controls.Add(tabs);
        root.Controls.Add(card, 0, 1);
        Controls.Add(root);
    }

    private Control BuildControlCard()
    {
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 10, 0, 0),
            Padding = new Padding(18, 12, 16, 12)
        };
        var rows = Stack(card.BackColor, 2, -1);
        var statusLabel = UiTheme.MakeLabel("守护状态", UiTheme.BodyBold, UiTheme.Text);
        var shortcutLabel = UiTheme.MakeLabel("全局快捷键", UiTheme.BodyBold, UiTheme.Text);
        statusLabel.MinimumSize = shortcutLabel.MinimumSize = new Size(74, 0);
        var status = Inline(card.BackColor, statusLabel, guardBadge, summaryLabel);
        summaryLabel.Margin = new Padding(14, 0, 0, 0);
        var actions = Inline(card.BackColor, scanButton, captureBaselineButton, undoRestoreButton, restoreAllButton);
        rows.Controls.Add(Bar(card.BackColor, status, actions, new Padding(0, 0, 0, 10)), 0, 0);

        hotkeyRecorder.Size = new Size(236, 34);
        hotkeyRecorder.AccessibleName = "录制全局快捷键";
        panelTips.SetToolTip(hotkeyRecorder, "点击并按下组合键。字母或数字需至少两个修饰键，如 Ctrl+Alt+R。按 Esc 取消，Backspace 清空。");
        panelTips.SetToolTip(restoreAllButton, "同时归位漂移窗口并召回异常窗口。全局快捷键执行相同操作。");
        var hotkeyRow = Inline(card.BackColor, shortcutLabel, hotkeyRecorder, applyHotkeyButton, removeHotkeyButton, hotkeyBadge);
        hotkeyBadge.Margin = new Padding(14, 0, 0, 0);
        rows.Controls.Add(hotkeyRow, 0, 1);
        card.Controls.Add(rows);
        return card;
    }

    private Control BuildDriftTab()
    {
        var page = Stack(UiTheme.Card, 2, 1);
        var filters = Inline(UiTheme.Card, onlyDriftedToggle, lockBaselineToggle,
            UiTheme.MakeLabel(BaselineNote, UiTheme.Small, UiTheme.TextMuted));
        lockBaselineToggle.Margin = new Padding(24, 0, 0, 0);
        panelTips.SetToolTip(lockBaselineToggle, BaselineHint);
        page.Controls.Add(Bar(UiTheme.Card, filters, driftTopologyHint, new Padding(0, 2, 0, 10)), 0, 0);

        var split = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 74));
        split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 26));
        split.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var left = Stack(UiTheme.Card, 2, 0);
        left.Margin = new Padding(0, 0, 14, 0);
        left.Controls.Add(new ListFrame(driftList, "暂无可记录的窗口"), 0, 0);
        var actions = Inline(UiTheme.Card, restoreSelectedDriftButton, updateSelectedBaselineButton, ignoreDriftProcessButton);
        actions.Margin = new Padding(0, 10, 0, 0);
        left.Controls.Add(actions, 0, 1);
        split.Controls.Add(left, 0, 0);
        split.Controls.Add(BuildPresetCard(), 1, 0);
        page.Controls.Add(split, 0, 1);
        return page;
    }

    private static RoundedPanel SectionCard(bool last) => new()
    {
        Dock = DockStyle.Fill, BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Canvas, 0.45F),
        Padding = new Padding(12), Margin = last ? Padding.Empty : new Padding(0, 0, 10, 0), Radius = 10
    };

    private static TableLayoutPanel ButtonGrid(Color color, int columns, params VaultButton[] buttons)
    {
        int rows = buttons.Length / columns;
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = columns, RowCount = rows,
            BackColor = color, Margin = new Padding(0, 10, 0, 0)
        };
        for (int col = 0; col < columns; col++)
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, columns == 3 && col == 2 ? 1.4F : 1F));
        for (int row = 0; row < rows; row++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            int col = i % columns, row = i / columns;
            button.Dock = DockStyle.Fill;
            button.MinimumSize = new Size(0, 32);
            button.Padding = new Padding(4, 4, 4, 4);
            button.Margin = new Padding(col == 0 ? 0 : 4, row == 0 ? 0 : 8, col == columns - 1 ? 0 : 4, 0);
            grid.Controls.Add(button, col, row);
        }
        return grid;
    }

    private Control BuildPresetCard()
    {
        var card = SectionCard(last: true);
        var grid = Stack(card.BackColor, 3, 1);
        grid.Controls.Add(Bar(card.BackColor, UiTheme.MakeLabel("命名预设", UiTheme.Subheading, UiTheme.Text),
            presetCountLabel, new Padding(0, 0, 0, 10)), 0, 0);
        presetsList.ItemHeight = RowHeight;
        presetsList.DrawItem += DrawPresetItem;
        presetsList.SelectedIndexChanged += (_, _) => UpdatePresetActionButtons();
        grid.Controls.Add(new ListFrame(presetsList, "暂无预设\n可将当前窗口布局保存为预设"), 0, 1);
        grid.Controls.Add(ButtonGrid(card.BackColor, 2,
            savePresetButton, restorePresetButton, renamePresetButton, deletePresetButton), 0, 2);
        card.Controls.Add(grid);
        return card;
    }

    private Control BuildWindowsTab()
    {
        var page = Stack(UiTheme.Card, 3, 1);
        page.Controls.Add(Bar(UiTheme.Card, onlyAnomaliesToggle, windowCountHint, new Padding(0, 2, 0, 10)), 0, 0);
        page.Controls.Add(new ListFrame(windowsList, "未检测到异常窗口"), 0, 1);
        var actions = Inline(UiTheme.Card, rescueSelectedButton, ignoreProcessButton, ignoreClassButton);
        var note = UiTheme.MakeLabel("仅可召回判定为异常的窗口", UiTheme.Small, UiTheme.TextMuted);
        page.Controls.Add(Bar(UiTheme.Card, actions, note, new Padding(0, 10, 0, 0)), 0, 2);
        return page;
    }

    private Control BuildHistoryTab()
    {
        var page = Stack(UiTheme.Card, 2, 0);
        page.Controls.Add(new ListFrame(historyList, "暂无恢复记录\n窗口归位、召回与撤回操作将显示在这里"), 0, 0);
        var note = UiTheme.MakeLabel("保留最近 200 条记录，选中一行可在底部查看详情。", UiTheme.Small, UiTheme.TextMuted);
        page.Controls.Add(Bar(UiTheme.Card, note, clearHistoryButton, new Padding(0, 10, 0, 0)), 0, 1);
        return page;
    }

    private Control BuildSettingsTab()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1,
            BackColor = UiTheme.Card, Margin = Padding.Empty
        };
        for (int col = 0; col < 4; col++) page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, col < 2 ? 23 : 27));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        panelTips.SetToolTip(posAutoWakeToggle, "唤醒、切换屏幕或远程会话后，自动归位漂移窗口。");
        panelTips.SetToolTip(posLockBaselineToggle, BaselineHint);
        panelTips.SetToolTip(posMinNormalToggle, "仅校准还原位置，保持窗口最小化。");
        panelTips.SetToolTip(autoWakeToggle, "唤醒、切换屏幕或远程会话后，在 1.5、4 和 7.5 秒时自动巡检。");
        panelTips.SetToolTip(activateToggle, "激活或取消最小化时立即检查窗口是否异常。");
        panelTips.SetToolTip(flatBarToggle, "恢复 Chrome、Edge 等浏览器异常塌陷的窗口高度。");
        panelTips.SetToolTip(gameSilentToggle, "当前台为全屏或无边框游戏时，暂停自动恢复。");
        panelTips.SetToolTip(notificationsToggle, "自动召回或归位窗口后显示托盘通知。");

        page.Controls.Add(BuildPolicyCard("位置记忆", "按屏幕组合记录位置与大小",
            [posEnabledToggle, posAutoWakeToggle, posLockBaselineToggle, posSyncSizeToggle, posMinNormalToggle],
            BuildThresholdEditor()), 0, 0);
        page.Controls.Add(BuildPolicyCard("异常召回", "检测屏外、坐标死锁和扁条窗口",
            [enabledToggle, autoWakeToggle, activateToggle, flatBarToggle, gameSilentToggle, excludeOwnedToggle, notificationsToggle]), 1, 0);
        page.Controls.Add(BuildWhitelistCard("忽略进程", "按应用进程名排除窗口", processCountLabel,
            ignoredProcessesList, addProcessButton, removeProcessButton, resetProcessButton, last: false), 2, 0);
        page.Controls.Add(BuildWhitelistCard("忽略类名", "按窗口类名排除窗口", classCountLabel,
            ignoredClassesList, addClassButton, removeClassButton, resetClassButton, last: true), 3, 0);
        return page;
    }

    private Control BuildPolicyCard(string title, string subtitle, ToggleSwitch[] switches, Control? editor = null)
    {
        var card = SectionCard(last: false);
        var grid = Stack(card.BackColor, 3, 2);
        grid.Controls.Add(UiTheme.MakeLabel(title, UiTheme.Subheading, UiTheme.Text), 0, 0);
        var hint = UiTheme.MakeLabel(subtitle, UiTheme.Small, UiTheme.TextMuted);
        hint.Margin = new Padding(0, 4, 0, 8);
        grid.Controls.Add(hint, 0, 1);

        // Both policy columns share the same seven row slots. The threshold editor uses the final two.
        var rows = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7,
            BackColor = card.BackColor, Margin = Padding.Empty
        };
        rows.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows.RowCount; i++) rows.RowStyles.Add(new RowStyle(SizeType.Percent, 1));
        for (int i = 0; i < switches.Length; i++)
        {
            var toggle = switches[i];
            toggle.Anchor = AnchorStyles.Left;
            toggle.Margin = Padding.Empty;
            if (i == 0) toggle.Font = UiTheme.BodyBold;
            if (toggle == posLockBaselineToggle)
            {
                var note = UiTheme.MakeLabel(BaselineNote, UiTheme.Small, UiTheme.TextMuted);
                var stack = Inline(card.BackColor, toggle, note);
                stack.FlowDirection = FlowDirection.TopDown;
                note.Margin = new Padding(46, 0, 0, 0);
                rows.Controls.Add(stack, 0, i);
            }
            else rows.Controls.Add(toggle, 0, i);
        }
        if (editor is not null)
        {
            rows.Controls.Add(editor, 0, switches.Length);
            rows.SetRowSpan(editor, rows.RowCount - switches.Length);
        }
        grid.Controls.Add(rows, 0, 2);
        card.Controls.Add(grid);
        return card;
    }

    private Control BuildThresholdEditor()
    {
        Color background = UiTheme.Blend(UiTheme.Card, UiTheme.Canvas, 0.45F);
        var editor = Stack(background, 2, -1);
        editor.Dock = DockStyle.None;
        editor.Anchor = AnchorStyles.Left;
        var label = UiTheme.MakeLabel($"漂移阈值（{WindowPositionGuardSettings.MinDriftThresholdPx}–{WindowPositionGuardSettings.MaxDriftThresholdPx} px）",
            UiTheme.SmallBold, UiTheme.TextMuted);
        label.Margin = new Padding(0, 0, 0, 6);
        editor.Controls.Add(label, 0, 0);
        thresholdInput.AccessibleName = "漂移阈值（像素）";
        thresholdBox = new RoundedPanel
        {
            Size = new Size(72, 32), BackColor = UiTheme.Surface, BorderColor = UiTheme.Border,
            Radius = 7, Padding = new Padding(6, 8, 6, 4)
        };
        thresholdInput.Enter += (_, _) => thresholdBox.BorderColor = UiTheme.Accent;
        thresholdInput.Leave += (_, _) => thresholdBox.BorderColor = UiTheme.Border;
        thresholdInput.TextChanged += (_, _) =>
            thresholdBox.BorderColor = thresholdInput.Focused ? UiTheme.Accent : UiTheme.Border;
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
        applyThresholdButton.MinimumSize = new Size(68, 32);
        applyThresholdButton.Padding = new Padding(10, 3, 10, 3);
        editor.Controls.Add(Inline(background, thresholdBox, applyThresholdButton), 0, 1);
        return editor;
    }

    private static Control BuildWhitelistCard(string title, string subtitle, Label countLabel, ListBox list,
        VaultButton add, VaultButton remove, VaultButton reset, bool last)
    {
        var card = SectionCard(last);
        var grid = Stack(card.BackColor, 4, 2);
        grid.Controls.Add(Bar(card.BackColor, UiTheme.MakeLabel(title, UiTheme.Subheading, UiTheme.Text),
            countLabel, Padding.Empty), 0, 0);
        var hint = UiTheme.MakeLabel(subtitle, UiTheme.Small, UiTheme.TextMuted);
        hint.Margin = new Padding(0, 4, 0, 12);
        grid.Controls.Add(hint, 0, 1);
        list.Resize += (_, _) => FitWhitelistRows(list);
        grid.Controls.Add(new ListFrame(list, "暂无" + title), 0, 2);
        grid.Controls.Add(ButtonGrid(card.BackColor, 3, add, remove, reset), 0, 3);
        card.Controls.Add(grid);
        return card;
    }

    private static void FitWhitelistRows(ListBox list)
    {
        // Keep both lists aligned and show all 16 default exclusions at the standard window size.
        int height = Math.Clamp(list.ClientSize.Height / 16, UiTheme.ScaleLogical(list, 22), UiTheme.ScaleLogical(list, 30));
        if (list.ItemHeight != height) list.ItemHeight = height;
    }

    private sealed class ListFrame : RoundedPanel
    {
        private readonly Label empty;

        public ListFrame(Control list, string message)
        {
            Dock = DockStyle.Fill;
            Radius = 8;
            Padding = new Padding(list is ListBox ? 4 : 2);
            list.Margin = Padding.Empty;
            empty = UiTheme.MakeLabel(message, UiTheme.Body, UiTheme.TextMuted, autoSize: false);
            empty.BackColor = UiTheme.Card;
            empty.TextAlign = ContentAlignment.MiddleCenter;
            empty.Dock = DockStyle.Fill;
            Controls.Add(empty);
            Controls.Add(list);
        }

        public static void UpdateHint(Control list, int count, string? message = null)
        {
            if (list.Parent is not ListFrame frame) return;
            if (count == 0 && message is not null) frame.empty.Text = message;
            frame.empty.Visible = count == 0;
        }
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
            if (isRec) SetHotkeyBadge("正在录制", UiTheme.Sky, "按 Esc 取消，Backspace 清空。");
        };
        hotkeyRecorder.RecordingCancelled += (_, _) =>
        {
            ApplyHotkeyBadge(controller.CurrentHotkeyState);
            UpdateHotkeyButtons(controller.Settings.Hotkey, controller.CurrentHotkeyState);
        };
        hotkeyRecorder.DraftChanged += (_, _) =>
        {
            UpdateHotkeyButtons(controller.Settings.Hotkey, controller.CurrentHotkeyState);
            ApplyHotkeyBadge(controller.CurrentHotkeyState);
        };
        hotkeyRecorder.ValidationError += message =>
        {
            SetHotkeyBadge("组合键无效", UiTheme.Danger, message);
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
            SetHotkeyBadge("快捷键无效", UiTheme.Danger, msg);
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

    private static string RectLines(WinRect rect, string state = "") =>
        $"({rect.Left}, {rect.Top})\n{rect.Width} × {rect.Height}{state}";

    private void PopulateDriftList()
    {
        nint? selectedHandle = SelectedDriftEvaluation()?.Window.Handle;
        var pg = controller.PositionGuard;
        var all = pg.LastEvaluations.Where(e => e.Status != WindowDriftStatus.Excluded).ToList();
        var visible = onlyDriftedToggle.Checked
            ? all.Where(e => e.Status == WindowDriftStatus.Drifted).ToList()
            : all;

        string topoSummary = WindowPositionEvaluator.FormatMonitorsSummary(pg.LastMonitors);
        string screens = pg.LastMonitors.Count > 3 ? $"{pg.LastMonitors.Count} 个屏幕" : topoSummary;
        driftTopologyHint.Text = pg.HasBaselineForCurrentTopology
            ? $"当前屏幕   {screens}    ·    显示 {visible.Count} 个窗口"
            : $"当前屏幕   {screens}    ·    暂无基线，请先记录当前窗口位置";
        if (panelTips.GetToolTip(driftTopologyHint) != topoSummary)
            panelTips.SetToolTip(driftTopologyHint, topoSummary);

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
                string state = eval.Window.IsZoomed ? "  最大化" : eval.Window.IsIconic ? "  最小化" : "";
                string recordedStr = eval.Baseline is { } b
                    ? RectLines(b.NormalRect, b.IsMaximized ? "  最大化" : "")
                    : "—";
                string delta = eval.FormatDelta();

                var item = new ListViewItem(statusText)
                {
                    Tag = eval,
                    ToolTipText = $"{proc} · {title}\n当前：{currentRect.FormatCompact()}{state}\n基线：{recordedStr.Replace('\n', ' ')}\n偏移：{delta}\n{eval.Reason}"
                };
                item.SubItems.Add($"{proc}\n{title}");
                item.SubItems.Add(RectLines(currentRect, state));
                item.SubItems.Add(recordedStr);
                item.SubItems.Add(delta);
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
        ListFrame.UpdateHint(driftList, visible.Count, onlyDriftedToggle.Checked
            ? "没有漂移窗口\n关闭“仅显示已漂移”可查看其他窗口" : "暂无可记录的窗口");
        driftList.FitColumns();
        UpdateDriftActionButtons();
    }

    private void PopulatePresetsList()
    {
        string? prevId = (presetsList.SelectedItem as WindowPositionPreset)?.Id;
        var presets = controller.PositionGuard.Presets;
        presetCountLabel.Text = $"{presets.Count} 份";
        ListFrame.UpdateHint(presetsList, presets.Count);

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
        PaintRow(e.Graphics, presetsList, e.Bounds, selected, true, e.Index % 2 != 0);
        int padX = UiTheme.ScaleLogical(this, 10);
        int line = UiTheme.ScaleLogical(this, 20);
        var titleRect = new Rectangle(e.Bounds.X + padX, e.Bounds.Y + e.Bounds.Height / 2 - line, e.Bounds.Width - padX * 2, line);
        if (titleRect.Width <= 0) return;
        var fonts = UiTheme.For(presetsList);
        TextRenderer.DrawText(e.Graphics, preset.Name, fonts.BodyBold, titleRect, UiTheme.Text, CellText);

        string currentTopo = controller.PositionGuard.CurrentTopologyKey;
        bool topoMatches = StringComparer.Ordinal.Equals(preset.TopologyKey, currentTopo);
        string meta = $"{preset.Windows.Count} 窗口 · {preset.Monitors.Count} 屏";
        var metaRect = titleRect;
        metaRect.Offset(0, line);
        if (!string.IsNullOrEmpty(currentTopo))
        {
            string tag = topoMatches ? "屏幕匹配" : "需跨屏适配";
            int tagWidth = TextRenderer.MeasureText(e.Graphics, tag, fonts.SmallBold,
                new Size(int.MaxValue, line), CellText).Width;
            TextRenderer.DrawText(e.Graphics, tag, fonts.SmallBold, metaRect,
                topoMatches ? UiTheme.Accent : UiTheme.Amber, CellText | TextFormatFlags.Right);
            metaRect.Width -= tagWidth + padX;
        }
        if (metaRect.Width > 0)
            TextRenderer.DrawText(e.Graphics, meta, fonts.Small, metaRect, UiTheme.TextMuted, CellText);
    }

    private void PopulateWindowsList()
    {
        nint? selectedHandle = SelectedEvaluation()?.Window.Handle;
        var all = controller.LastEvaluations;
        var visible = onlyAnomaliesToggle.Checked
            ? all.Where(e => e.Anomaly != WindowAnomalyKind.None).ToList()
            : all.ToList();

        windowCountHint.Text = onlyAnomaliesToggle.Checked
            ? $"共监测 {all.Count} 个窗口    ·    异常 {visible.Count}"
            : $"显示全部 {visible.Count} 个窗口，包含正常及已排除的窗口";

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
                    ToolTipText = $"{proc} · {title}\n类名：{eval.Window.ClassName}\n当前：{eval.Window.WindowRect.FormatCompact()}\n还原：{eval.Window.NormalRect.FormatCompact()}\n判定：{eval.Reason}"
                };
                item.SubItems.Add($"{proc}\n{title}");
                item.SubItems.Add(RectLines(eval.Window.WindowRect));
                item.SubItems.Add(RectLines(eval.Window.NormalRect));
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
        ListFrame.UpdateHint(windowsList, visible.Count, onlyAnomaliesToggle.Checked
            ? "未检测到异常窗口\n关闭“仅显示异常窗口”可查看全部窗口" : "暂无监测窗口");
        windowsList.FitColumns();
        UpdateWindowActionButtons();
    }

    private static string OutcomeText(WindowRescueRecord record) =>
        record.Outcome == WindowRescueOutcome.Rescued && record.Anomaly == WindowAnomalyKind.PositionDrifted
            ? "已归位" : WindowRescueEvaluator.OutcomeDisplayName(record.Outcome);

    private void PopulateHistoryList()
    {
        populatingLists = true;
        historyList.BeginUpdate();
        try
        {
            historyList.Items.Clear();
            foreach (WindowRescueRecord rec in controller.History)
            {
                string after = rec.AfterRect.IsEmpty ? "未移动" : rec.AfterRect.FormatCompact();
                string coords = $"前  {rec.BeforeRect.FormatCompact()}\n后  {after}";
                string outcomeText = OutcomeText(rec);
                string detailCol = string.IsNullOrWhiteSpace(rec.Details) ? outcomeText : $"{outcomeText}\n{rec.Details}";

                var item = new ListViewItem($"{rec.Timestamp.LocalDateTime:HH:mm:ss}\n{rec.Timestamp.LocalDateTime:MM-dd}")
                {
                    Tag = rec,
                    ToolTipText = $"{rec.Trigger} | {rec.ProcessName} · {rec.Title}\n{coords}\n{detailCol}"
                };
                item.SubItems.Add(rec.Trigger);
                item.SubItems.Add($"{rec.ProcessName}\n{rec.Title}");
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
        ListFrame.UpdateHint(historyList, historyList.Items.Count);
        historyList.FitColumns();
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
        ListFrame.UpdateHint(box, items.Count);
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

    private const TextFormatFlags CellText = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;

    private static void PaintRow(Graphics graphics, Control owner, Rectangle bounds, bool selected, bool first, bool alternate)
    {
        var background = selected ? UiTheme.Blend(UiTheme.Card, UiTheme.Accent, 0.14F)
            : alternate ? UiTheme.Blend(UiTheme.Card, UiTheme.Surface, 0.36F) : UiTheme.Card;
        using var fill = new SolidBrush(background);
        graphics.FillRectangle(fill, bounds);
        if (selected && first)
        {
            using var stripe = new SolidBrush(UiTheme.Accent);
            graphics.FillRectangle(stripe, bounds.X, bounds.Y, UiTheme.ScaleLogical(owner, 3), bounds.Height);
        }
    }

    private sealed class RescueListView : ListView
    {
        private readonly (string Title, int Weight)[] columns;
        private readonly ListMode mode;
        private bool fitting;

        public RescueListView(ListMode mode, params (string Title, int Weight)[] columns)
        {
            this.mode = mode;
            this.columns = columns;
            DoubleBuffered = true;
            View = View.Details;
            FullRowSelect = true;
            HideSelection = false;
            ShowItemToolTips = true;
            BorderStyle = BorderStyle.None;
            BackColor = UiTheme.Card;
            ForeColor = UiTheme.Text;
            Font = UiTheme.Subheading;
            OwnerDraw = true;
            HeaderStyle = ColumnHeaderStyle.Nonclickable;
            Dock = DockStyle.Fill;
            Margin = Padding.Empty;
            foreach (var column in columns) Columns.Add(column.Title, column.Weight);
            DrawItem += (_, e) => e.DrawDefault = false;
            DrawColumnHeader += DrawHeading;
            DrawSubItem += DrawCell;
            ClientSizeChanged += (_, _) => FitColumns();
            VisibleChanged += (_, _) => FitColumns();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            UiTheme.SetNativeTheme(Handle, "DarkMode_Explorer");
            IntPtr header = SendMessage(Handle, 0x101F /* LVM_GETHEADER */, IntPtr.Zero, IntPtr.Zero);
            if (header != IntPtr.Zero) UiTheme.SetNativeTheme(header, "DarkMode_ItemsView");
            FitColumns();
        }

        public void FitColumns()
        {
            if (fitting || IsDisposed || !IsHandleCreated || !Visible || ClientSize.Width < 100) return;
            fitting = true;
            try
            {
                // Round cumulative percentages to keep the last column inside the native client area.
                // First shrink columns, then grow them so a transient scrollbar cannot steal row space.
                int width = ClientSize.Width - 2;
                for (int pass = 0; pass < 2; pass++)
                {
                    int percent = 0, left = 0;
                    for (int i = 0; i < columns.Length; i++)
                    {
                        percent += columns[i].Weight;
                        int right = width * percent / 100;
                        int desired = right - left;
                        int current = Columns[i].Width;
                        if (pass == 0 ? current > desired : current < desired)
                            Columns[i].Width = desired;
                        left = right;
                    }
                }
            }
            finally { fitting = false; }
        }

        private void DrawHeading(object? sender, DrawListViewColumnHeaderEventArgs e)
        {
            using var fill = new SolidBrush(UiTheme.Surface);
            e.Graphics.FillRectangle(fill, e.Bounds);
            var bounds = Rectangle.Inflate(e.Bounds, -UiTheme.ScaleLogical(this, 10), 0);
            if (bounds.Width > 0)
                TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", UiTheme.For(this).SmallBold, bounds, UiTheme.TextMuted, CellText);
            using var line = new Pen(UiTheme.Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        }

        private void DrawCell(object? sender, DrawListViewSubItemEventArgs e)
        {
            if (e.Item is null || e.SubItem is null) return;
            int col = e.ColumnIndex;
            var bounds = e.Bounds;
            if (col == 0) bounds.Width = Columns[0].Width;
            PaintRow(e.Graphics, this, bounds, e.Item.Selected, col == 0, e.ItemIndex % 2 != 0);
            bounds.Inflate(-UiTheme.ScaleLogical(this, 10), 0);
            if (bounds.Width <= 0) return;

            string text = e.SubItem.Text;
            var fonts = UiTheme.For(this);
            if (mode != ListMode.History && col == 0)
            {
                DrawStatus(e.Graphics, bounds, text, ResolveRowStatusColor(e.Item.Tag));
                return;
            }
            if (mode != ListMode.History && col == 4)
            {
                bool drifted = e.Item.Tag is WindowDriftEvaluation { Status: WindowDriftStatus.Drifted };
                DrawWrapped(e.Graphics, bounds, text, drifted ? fonts.Mono : fonts.Small,
                    drifted ? UiTheme.Amber : UiTheme.TextMuted);
                return;
            }
            if (mode == ListMode.History && col is 1 or 3)
            {
                DrawWrapped(e.Graphics, bounds, text, fonts.Small, UiTheme.TextMuted);
                return;
            }

            bool numeric = mode == ListMode.History ? col is 0 or 4 : col is 2 or 3;
            var firstFont = numeric ? fonts.Mono : fonts.BodyBold;
            var secondFont = numeric ? fonts.Mono : fonts.Small;
            var color = mode == ListMode.History && col == 5 ? ResolveRowStatusColor(e.Item.Tag) : UiTheme.Text;
            int split = text.IndexOf('\n');
            if (split < 0)
            {
                TextRenderer.DrawText(e.Graphics, text, firstFont, bounds, color, CellText);
                return;
            }

            int line = UiTheme.ScaleLogical(this, 20);
            var top = new Rectangle(bounds.X, bounds.Y + bounds.Height / 2 - line, bounds.Width, line);
            TextRenderer.DrawText(e.Graphics, text.AsSpan(0, split), firstFont, top, color, CellText);
            top.Offset(0, line);
            TextRenderer.DrawText(e.Graphics, text.AsSpan(split + 1), secondFont, top, UiTheme.TextMuted, CellText);
        }

        private void DrawStatus(Graphics graphics, Rectangle bounds, string text, Color color)
        {
            int padding = UiTheme.ScaleLogical(this, 8);
            int height = UiTheme.ScaleLogical(this, 24);
            var font = UiTheme.For(this).SmallBold;
            int width = TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, height), CellText).Width;
            var badge = new Rectangle(bounds.X, bounds.Y + (bounds.Height - height) / 2,
                Math.Min(bounds.Width, width + padding * 2), height);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = UiTheme.RoundedRect(badge, UiTheme.ScaleLogical(this, 6));
            using var fill = new SolidBrush(UiTheme.Blend(UiTheme.Card, color, 0.12F));
            graphics.FillPath(fill, path);
            TextRenderer.DrawText(graphics, text, font, badge, color, CellText | TextFormatFlags.HorizontalCenter);
        }

        private static void DrawWrapped(Graphics graphics, Rectangle bounds, string text, Font font, Color color)
        {
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.TextBoxControl;
            var measured = TextRenderer.MeasureText(graphics, text, font, new Size(bounds.Width, int.MaxValue), flags);
            if (measured.Height < bounds.Height) bounds.Y += (bounds.Height - measured.Height) / 2;
            TextRenderer.DrawText(graphics, text, font, bounds, color, flags);
        }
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

    private void ShowFullItemNames(ListBox list)
    {
        list.MouseMove += (_, e) =>
        {
            int index = list.IndexFromPoint(e.Location);
            string name = index >= 0 && index < list.Items.Count
                ? list.Items[index] is WindowPositionPreset preset ? preset.Name : list.Items[index]?.ToString() ?? ""
                : "";
            if (panelTips.GetToolTip(list) != name) panelTips.SetToolTip(list, name);
        };
    }

    private static ListBox CreateDarkListBox()
    {
        var box = new ListBox
        {
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false,
            BackColor = UiTheme.Card, ForeColor = UiTheme.Text, Font = UiTheme.Body,
            DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 30
        };
        box.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= box.Items.Count) return;
            if (box.Items[e.Index] is WindowPositionPreset) return; // Presets have custom two-line DrawPresetItem
            bool selected = (e.State & DrawItemState.Selected) != 0;
            PaintRow(e.Graphics, box, e.Bounds, selected, true, e.Index % 2 != 0);
            string text = box.Items[e.Index]?.ToString() ?? "";
            var rect = Rectangle.Inflate(e.Bounds, -UiTheme.ScaleLogical(box, 8), 0);
            if (rect.Width > 0)
                TextRenderer.DrawText(e.Graphics, text, box.Font, rect, selected ? UiTheme.Text : UiTheme.TextMuted, CellText);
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
            return new Size(measured.Width + UiTheme.ScaleLogical(this, 34), UiTheme.ScaleLogical(this, 26));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (Width <= 4 || Height <= 4) return;
            Color parent = Parent?.BackColor ?? UiTheme.Card;
            e.Graphics.Clear(parent);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using var path = UiTheme.RoundedRect(bounds, Height / 2F);
            using (var fill = new SolidBrush(UiTheme.Blend(parent, pillColor, 0.11F))) e.Graphics.FillPath(fill, path);
            using (var pen = new Pen(UiTheme.Blend(parent, pillColor, 0.32F))) e.Graphics.DrawPath(pen, path);
            int diameter = UiTheme.ScaleLogical(this, 6);
            using var dot = new SolidBrush(pillColor);
            e.Graphics.FillEllipse(dot, UiTheme.ScaleLogical(this, 10), (Height - diameter) / 2, diameter, diameter);
            int left = UiTheme.ScaleLogical(this, 22);
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(left, 0, Width - left, Height), pillColor, CellText);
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
            var bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using var path = UiTheme.RoundedRect(bounds, UiTheme.ScaleLogical(this, 8));
            Color fillCol = recording ? UiTheme.Blend(UiTheme.Surface, UiTheme.Accent, 0.14F) : UiTheme.Surface;
            Color borderCol = recording || Focused ? UiTheme.Accent : hasUnappliedDraft ? UiTheme.Sky : UiTheme.Border;
            using (var fill = new SolidBrush(fillCol)) e.Graphics.FillPath(fill, path);
            using (var pen = new Pen(borderCol, recording ? 1.5F : 1F)) e.Graphics.DrawPath(pen, path);

            string display = recording
                ? "请按下组合键，Esc 取消"
                : string.IsNullOrEmpty(draftHotkey) ? "点击录制快捷键" : draftHotkey;
            Color textCol = recording ? UiTheme.AccentHover : string.IsNullOrEmpty(draftHotkey) ? UiTheme.TextDim : UiTheme.Text;
            Font font = recording || string.IsNullOrEmpty(draftHotkey) ? UiTheme.For(this).Small : Font;
            var textRect = Rectangle.Inflate(ClientRectangle, -UiTheme.ScaleLogical(this, 10), 0);
            TextRenderer.DrawText(e.Graphics, display, font, textRect, textCol,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
    }
}
