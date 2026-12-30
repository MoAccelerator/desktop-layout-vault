using SystemEvents = Microsoft.Win32.SystemEvents;
using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace DesktopLayoutVault;

internal sealed class MainForm : ChromeForm
{
    private const int MaxAutoRestoreAttempts = 4; // the first attempt plus three delayed retries
    private const int MaxTrayDesktopWaits = 24;   // about two minutes of quiet retries after logon

    private readonly LayoutStore store = new();
    private readonly OffscreenCollectionEngine collectionEngine;
    private readonly WindowRescueController rescueController;
    private readonly WindowRescuePanel rescuePanel;
    private readonly TopNavTab layoutsNavTab = new("桌面图标布局", VaultCommand.Open);
    private readonly TopNavTab rescueNavTab = new("窗口守护与防漂移", VaultCommand.Guard);
    private readonly GuardSummary navGuardSummary = new(UiTheme.Small);
    private readonly Panel layoutsPage = new() { Dock = DockStyle.Fill, BackColor = UiTheme.Background, Margin = Padding.Empty };
    private readonly bool isRenderPreview;
    private static readonly string VersionLabel = "v" + typeof(MainForm).Assembly.GetName().Version?.ToString(3);
    protected override string CaptionBadge => VersionLabel;
    private StoreSettings settings = new();
    private TrayPopupMenu? trayMenu;
    private int activeWorkspaceTab;

    private readonly ListBox layouts = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 70,
        IntegralHeight = false, BackColor = UiTheme.Card, ForeColor = UiTheme.Text, Margin = new Padding(0, 6, 0, 6)
    };
    private readonly Label layoutCount = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly Label currentTitle = UiTheme.MakeLabel("正在读取屏幕…", UiTheme.Subheading, UiTheme.Text);
    private readonly Label currentDetail = UiTheme.MakeLabel("", UiTheme.Body, UiTheme.TextMuted);
    private readonly Label cacheNotice = UiTheme.MakeLabel("正在后台保护 Windows 原始缓存…", UiTheme.Small, UiTheme.TextDim);
    private readonly Label selectedTitle = UiTheme.MakeLabel("选择一份布局", UiTheme.Heading, UiTheme.Text);
    private readonly Label selectedInfo = UiTheme.MakeLabel("每份保存都是独立记录，屏幕切换不会覆盖你的手动布局。", UiTheme.Body, UiTheme.TextMuted, autoSize: false);
    private readonly Label status = UiTheme.MakeLabel("准备就绪", UiTheme.Small, UiTheme.TextMuted);
    private readonly Label undoHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly Label autostartHint = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextDim);
    private readonly LayoutPreview preview = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
    private readonly ToggleSwitch showHistory = new("显示自动备份和恢复前备份") { Margin = new Padding(0, 2, 0, 2) };
    private readonly ToggleSwitch autoBackup = new("每 3 分钟自动备份");
    private readonly ToggleSwitch autoRestore = new("屏幕切换后恢复默认布局");
    private readonly ToggleSwitch startWithWindows = new("开机自启（托盘）");
    private readonly VaultButton saveButton = new("保存当前布局", ButtonKind.Primary, VaultCommand.Save);
    private readonly VaultButton historyButton = new("双屏历史记录");
    private readonly VaultButton importButton = new("导入布局");
    private readonly VaultButton dataButton = new("数据目录", ButtonKind.Subtle);
    private readonly VaultButton renameButton = new("重命名");
    private readonly VaultButton exportButton = new("导出");
    private readonly VaultButton deleteButton = new("删除", ButtonKind.Danger);
    private readonly VaultButton restore = new("恢复所选布局", ButtonKind.Primary, VaultCommand.DefaultLayout);
    private readonly VaultButton prefer = new("设为当前组合默认");
    private readonly VaultButton collectOffscreen = new("适配当前屏幕并收纳外屏");
    private readonly VaultButton undoCollection = new("撤回上次收纳");
    private readonly VaultButton cacheButton = new("查看原始缓存备份", ButtonKind.Subtle);
    private readonly VaultButton exitButton = new("退出程序", ButtonKind.Subtle);
    private readonly RoundedPanel banner = new()
    {
        Dock = DockStyle.Fill, Height = 78, Visible = false, Margin = new Padding(0, 14, 0, 0), Padding = new Padding(20, 10, 14, 10),
        BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Amber, 0.12F), BorderColor = UiTheme.Blend(UiTheme.Border, UiTheme.Amber, 0.45F),
        AccentStripe = UiTheme.Amber
    };
    private readonly Label bannerTitle = UiTheme.MakeLabel("", UiTheme.BodyBold, UiTheme.Amber);
    private readonly Label bannerText = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.Text, autoSize: false);
    private readonly VaultButton bannerResume = new("继续回滚", ButtonKind.Warning);
    private readonly VaultButton bannerOpen = new("打开清单");
    private readonly VaultButton bannerDismiss = new("已知晓，忽略", ButtonKind.Subtle);
    private readonly ToolTip tips = new() { AutoPopDelay = 12000, InitialDelay = 400 };
    private readonly System.Windows.Forms.Timer backupTimer = new() { Interval = 180000 };
    private readonly System.Windows.Forms.Timer displayTimer = new() { Interval = 8000 };
    private readonly System.Windows.Forms.Timer initializationRetry = new() { Interval = 5000 };
    private readonly System.Windows.Forms.Timer autoRestoreRetry = new() { Interval = 3000 };
    private readonly System.Windows.Forms.Timer rescueUiRefreshTimer = new() { Interval = 120 };
    private readonly NotifyIcon tray = new() { Icon = AppIcon.Tray, Text = "桌面布局保险箱" };
    private readonly Dictionary<string, string> topologyKeys = new(StringComparer.Ordinal);
    private readonly List<Control> actionControls = new();
    private readonly object autoBackupCacheLock = new();
    private readonly ManualResetEventSlim autoBackupIdle = new(initialState: true);

    private System.Threading.Timer? uiWatchdogTimer;
    private List<MonitorState> monitors = new();
    private List<PendingCollectionOperation> pendingOperations = new();
    private UndoSummary? undoSummary;
    private Task<string>? archiveTask;
    private DesktopSnapshot? lastAutoBackupSnapshot;
    private string? lastAutoBackupTopology;
    private string topology = "";
    private string archivePath = "";
    private string? lastInitializationError;
    private string? pendingAutoRestoreKey;
    private bool pendingAutoRestoreNeedsDeviation;
    private int autoRestoreAttempts;
    private int initializationAttempts;
    private int autoBackupRunning;
    private long desktopMutationEpoch;
    private long autoBackupCacheVersion;
    private bool initialized;
    private volatile bool busy;
    private volatile bool exiting;
    private volatile bool autoBackupEnabled = true;
    private bool startedInTray;
    private bool trayHintShown;
    private bool displayPending;
    private bool displayChangeObserved;
    private bool suppressToggleEvents;
    private bool showWindowPending;
    private bool showingWindow;
    private int? pendingShowTab;
    private volatile bool uiVisible;
    private volatile string lastUiStage = "startup";
    private int watchdogInTick;
    private int consecutiveMissedHeartbeats;
    private long lastWatchdogTick;
    private long watchdogSuppressUntilTick;
    private long lastHeartbeatTick;
    private long lastWatchdogAlertTick;
    private int heartbeatPending;
    private string lastRescueNavText = "";
    private bool lastRescueNavAlert;
    private DateTime? exitRequestedAt;

    public MainForm(bool isRenderPreview = false, bool startOnRescueTab = false, int initialRescueSubTab = 0)
        : base(resizable: true, minimize: true)
    {
        this.isRenderPreview = isRenderPreview;
        SuspendLayout();
        Text = "桌面布局保险箱";
        Size = new Size(1240, 840);
        MinimumSize = new Size(1080, 740);
        StartPosition = FormStartPosition.CenterScreen;
        if (isRenderPreview) PrepareOfflinePreview();
        collectionEngine = new OffscreenCollectionEngine(store);
        rescueController = CreateRescueController(isRenderPreview);
        rescuePanel = new WindowRescuePanel(rescueController, SaveAndApplyRescueSettings, SaveAndApplyPositionGuardSettings, SetStatus, () => DialogOwner);
        rescueController.StateChanged += OnRescueStateChanged;
        rescueController.EnvironmentEventObserved += _ =>
        {
            Volatile.Write(ref watchdogSuppressUntilTick, Environment.TickCount64 + 15000);
            Interlocked.Exchange(ref heartbeatPending, 0);
            Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
        };
        rescueController.NotificationRequested += (title, body, icon) =>
        {
            if (!IsDisposed && IsHandleCreated)
                BeginInvoke(() => { if (!IsDisposed) ShowTrayTip(title, body, icon); });
        };
        rescueController.StatusMessage += msg =>
        {
            if (!IsDisposed && IsHandleCreated)
                BeginInvoke(() => { if (!IsDisposed) SetStatus(msg); });
        };
        BuildUi();
        if (!isRenderPreview) BuildTray();
        rescuePanel.SelectSubTab(initialRescueSubTab);
        SelectWorkspaceTab(startOnRescueTab ? 1 : 0);
        VisibleChanged += (_, _) => uiVisible = Visible;
        backupTimer.Tick += (_, _) => StartBackgroundAutomaticBackup();
        rescueUiRefreshTimer.Tick += (_, _) =>
        {
            rescueUiRefreshTimer.Stop();
            if (IsDisposed || !Visible || activeWorkspaceTab != 1) return;
            lastUiStage = "rescue-refresh";
            try { rescuePanel.RefreshFromController(); }
            finally { lastUiStage = "idle"; }
        };
        displayTimer.Tick += (_, _) =>
        {
            // Modal dialogs pump timer events. Keep waiting instead of losing this notification.
            if (busy) return;
            displayTimer.Stop();
            Run(OnDisplayStable, interactive: false);
        };
        initializationRetry.Tick += (_, _) => TryInitialize();
        autoRestoreRetry.Tick += (_, _) =>
        {
            if (busy) return;
            autoRestoreRetry.Stop();
            Run(AttemptAutoRestore, interactive: false);
        };
        if (isRenderPreview)
        {
            Load += (_, _) => TryInitialize();
        }
        else
        {
            uiWatchdogTimer = new System.Threading.Timer(OnUiWatchdogTick, null, 5000, 5000);
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            Shown += (_, _) => BeginInvoke(() =>
            {
                if (!initialized) TryInitialize();
                WriteRuntimeStatus("window");
            });
        }
        FormClosing += (_, e) =>
        {
            if (!exiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                rescueUiRefreshTimer.Stop();
                Hide();
                WriteRuntimeStatus("tray");
                if (!trayHintShown)
                {
                    ShowTrayTip("已留在通知区域", "双击图标可打开；从右键菜单可完全退出。", ToolTipIcon.Info);
                    trayHintShown = true;
                }
            }
        };
        ResumeLayout(false);
        PerformLayout();
    }

    private IWin32Window? DialogOwner => Visible && WindowState != FormWindowState.Minimized ? this : null;
    private SavedLayout? Selected => layouts.SelectedItem as SavedLayout;

    #region Layout
    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(16, 14, 16, 6),
            BackColor = UiTheme.Background, Margin = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Controls.Add(root);

        root.Controls.Add(BuildTopNavBar(), 0, 0);

        var layoutsGrid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            BackColor = UiTheme.Background, Margin = Padding.Empty, Padding = Padding.Empty
        };
        layoutsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layoutsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layoutsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layoutsGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layoutsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layoutsGrid.Controls.Add(BuildBanner(), 0, 0);
        layoutsGrid.Controls.Add(BuildStatusCard(), 0, 1);
        layoutsGrid.Controls.Add(BuildWorkspace(), 0, 2);
        layoutsGrid.Controls.Add(BuildPreferences(), 0, 3);
        layoutsPage.Controls.Add(layoutsGrid);

        var pageHost = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.Background, Margin = Padding.Empty };
        pageHost.Controls.Add(rescuePanel);
        pageHost.Controls.Add(layoutsPage);
        root.Controls.Add(pageHost, 0, 1);

        status.Dock = DockStyle.Fill;
        status.AutoSize = false;
        status.Height = 24;
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.AutoEllipsis = true;
        status.Margin = new Padding(2, 4, 0, 0);
        root.Controls.Add(status, 0, 2);

        actionControls.AddRange([saveButton, historyButton, importButton, dataButton, renameButton, exportButton, deleteButton,
            restore, prefer, collectOffscreen, undoCollection, cacheButton, showHistory, autoBackup, autoRestore, startWithWindows,
            bannerResume, bannerOpen, bannerDismiss]);
        UpdateSelection();
    }

    private Control BuildTopNavBar()
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1,
            BackColor = UiTheme.Background, Margin = Padding.Empty
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var strip = new RoundedPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Size = Size.Empty,
            BackColor = UiTheme.Card, BorderColor = UiTheme.Border,
            Radius = 13, Padding = new Padding(4), Margin = Padding.Empty
        };
        var tabsFlow = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Size = Size.Empty,
            WrapContents = false, BackColor = strip.BackColor, Margin = Padding.Empty, Location = new Point(4, 4)
        };
        layoutsNavTab.Click += (_, _) => SelectWorkspaceTab(0);
        rescueNavTab.Click += (_, _) => SelectWorkspaceTab(1);
        rescueNavTab.Margin = Padding.Empty;
        tabsFlow.Controls.AddRange([layoutsNavTab, rescueNavTab]);
        strip.Controls.Add(tabsFlow);
        bar.Controls.Add(strip, 0, 0);

        navGuardSummary.Anchor = AnchorStyles.Left;
        navGuardSummary.Margin = new Padding(16, 0, 4, 0);
        navGuardSummary.Cursor = Cursors.Hand;
        navGuardSummary.Click += (_, _) => SelectWorkspaceTab(1);
        bar.Controls.Add(navGuardSummary, 1, 0);
        bar.Controls.Add(BuildActions(), 2, 0);
        return bar;
    }

    internal void SelectWorkspaceTab(int index)
    {
        activeWorkspaceTab = index == 1 ? 1 : 0;
        layoutsNavTab.Selected = activeWorkspaceTab == 0;
        rescueNavTab.Selected = activeWorkspaceTab == 1;
        layoutsPage.Visible = activeWorkspaceTab == 0;
        rescuePanel.Visible = activeWorkspaceTab == 1;
        rescueUiRefreshTimer.Stop();
        if (activeWorkspaceTab == 1) rescuePanel.RefreshFromController();
    }

    private Control BuildActions()
    {
        var actions = new FlowLayoutPanel
        {
            AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = Padding.Empty,
            BackColor = UiTheme.Background
        };
        saveButton.Click += (_, _) => Run(() => SaveCurrent(true));
        historyButton.Click += (_, _) => Run(() =>
        {
            var outcome = HistoricalRecovery.ShowDialogWithOutcome(this, store);
            RefreshCollectionState();
            if (outcome is null) return;
            InvalidateAutoBackupCache();
            RefreshList(outcome.Layout.Id);
            SetStatus(outcome.FromCollection
                ? "已按当前屏幕应用历史网格并完成收纳；如需撤销，可使用“撤回上次收纳”。"
                : "已生成待确认的历史布局；确认屏幕配置后，可手动尝试恢复。");
        });
        importButton.Click += (_, _) => Run(Import);
        dataButton.Click += (_, _) => Run(() => OpenFolder(store.RootPath));
        saveButton.Margin = Padding.Empty;
        actions.Controls.AddRange([dataButton, importButton, historyButton, saveButton]);
        return actions;
    }

    private Control BuildBanner()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty, BackColor = banner.BackColor };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bannerTitle.Margin = new Padding(0, 0, 0, 3);
        grid.Controls.Add(bannerTitle, 0, 0);
        bannerText.Dock = DockStyle.Fill;
        bannerText.AutoEllipsis = true;
        grid.Controls.Add(bannerText, 0, 1);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(12, 6, 0, 0), BackColor = banner.BackColor };
        bannerDismiss.Margin = Padding.Empty;
        actions.Controls.AddRange([bannerResume, bannerOpen, bannerDismiss]);
        grid.Controls.Add(actions, 1, 0);
        grid.SetRowSpan(actions, 2);
        banner.Controls.Add(grid);

        bannerResume.Click += (_, _) => Run(() =>
        {
            if (pendingOperations.FirstOrDefault() is not { } operation) return;
            var result = CollectionDialog.ResumeUnfinished(DialogOwner, store, operation);
            RefreshCollectionState();
            if (result is null) return;
            InvalidateAutoBackupCache();
            RefreshList(result.SavedLayoutId);
            SetStatus(result.Details);
        });
        bannerOpen.Click += (_, _) => Run(() =>
        {
            if (pendingOperations.FirstOrDefault() is { } operation) OpenFolder(operation.OperationDirectory);
        });
        bannerDismiss.Click += (_, _) => Run(() =>
        {
            if (pendingOperations.FirstOrDefault() is not { } operation) return;
            if (VaultDialog.Show(DialogOwner,
                    $"将“{operation.SourceName}”标记为已知晓？\n\n不会移动任何文件；操作清单仍保留在：\n{operation.OperationDirectory}\n\n请确认你已经手动检查过收纳文件夹与原路径。",
                    "忽略未完成的收纳", DialogKind.Warning, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes) return;
            collectionEngine.DismissUnfinishedOperation(operation.Id);
            RefreshCollectionState();
            SetStatus("已标记为已知晓；操作清单仍保留在数据目录中。");
        });
        tips.SetToolTip(bannerResume, "按存在性把仍在收纳文件夹中的项目移回原位置，不覆盖任何同名文件，然后恢复仍在桌面的图标位置。");
        return banner;
    }

    private Control BuildStatusCard()
    {
        var card = new RoundedPanel { Dock = DockStyle.Fill, Height = 98, Margin = new Padding(0, 14, 0, 0), Padding = new Padding(22, 12, 22, 10), AccentStripe = UiTheme.Accent };
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty, BackColor = card.BackColor };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        for (int i = 0; i < 3; i++) grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(currentTitle, 0, 0);
        currentDetail.Margin = new Padding(0, 4, 0, 0);
        grid.Controls.Add(currentDetail, 0, 1);
        cacheNotice.Margin = new Padding(0, 6, 0, 0);
        grid.Controls.Add(cacheNotice, 0, 2);
        var promise = UiTheme.MakeLabel("单屏、双屏分别保存\n恢复前自动创建撤销备份", UiTheme.Small, UiTheme.Accent);
        promise.TextAlign = ContentAlignment.TopRight;
        promise.Anchor = AnchorStyles.Right;
        grid.Controls.Add(promise, 1, 0);
        grid.SetRowSpan(promise, 3);
        card.Controls.Add(grid);
        return card;
    }

    private Control BuildWorkspace()
    {
        var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 14, 0, 0), BackColor = UiTheme.Background };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 338));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var sidebar = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(14, 14, 14, 12), Margin = new Padding(0, 0, 14, 0) };
        var side = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = Padding.Empty, BackColor = sidebar.BackColor };
        side.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        side.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        side.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        side.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var titleRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(2, 0, 0, 6), BackColor = sidebar.BackColor };
        titleRow.Controls.Add(UiTheme.MakeLabel("已保存的布局", UiTheme.Subheading, UiTheme.Text));
        layoutCount.Margin = new Padding(8, 4, 0, 0);
        titleRow.Controls.Add(layoutCount);
        side.Controls.Add(titleRow, 0, 0);
        showHistory.CheckedChanged += (_, _) => { if (initialized && !suppressToggleEvents) RefreshList(); };
        side.Controls.Add(showHistory, 0, 1);
        void FitRows() => layouts.ItemHeight = Math.Min(255, UiTheme.ScaleLogical(layouts, 70));
        layouts.HandleCreated += (_, _) => FitRows();
        layouts.DpiChangedAfterParent += (_, _) => FitRows();
        layouts.MouseMove += (_, e) =>
        {
            int i = layouts.IndexFromPoint(e.Location);
            string name = i >= 0 && i < layouts.Items.Count && layouts.Items[i] is SavedLayout s ? s.Name : "";
            if (tips.GetToolTip(layouts) != name) tips.SetToolTip(layouts, name);
        };
        layouts.DrawItem += DrawLayout;
        layouts.SelectedIndexChanged += (_, _) => UpdateSelection();
        UiTheme.UseDarkScrollbars(layouts);
        side.Controls.Add(layouts, 0, 2);
        var tools = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0), BackColor = sidebar.BackColor };
        renameButton.Click += (_, _) => Run(Rename);
        exportButton.Click += (_, _) => Run(Export);
        deleteButton.Click += (_, _) => Run(Delete);
        deleteButton.Margin = Padding.Empty;
        tools.Controls.AddRange([renameButton, exportButton, deleteButton]);
        side.Controls.Add(tools, 0, 3);
        sidebar.Controls.Add(side);
        workspace.Controls.Add(sidebar, 0, 0);

        var detailCard = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 14) };
        var detail = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Margin = Padding.Empty, BackColor = detailCard.BackColor };
        detail.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        selectedTitle.AutoSize = false;
        selectedTitle.Dock = DockStyle.Fill;
        selectedTitle.Height = 34;
        selectedTitle.AutoEllipsis = true;
        detail.Controls.Add(selectedTitle, 0, 0);
        selectedInfo.AutoSize = true;
        selectedInfo.Dock = DockStyle.Fill;
        selectedInfo.Margin = new Padding(0, 0, 0, 4);
        detail.Controls.Add(selectedInfo, 0, 1);
        detail.Controls.Add(preview, 0, 2);
        var legend = new ScreenLegend { Dock = DockStyle.Fill, Height = 22 };
        legend.Margin = new Padding(2, 0, 0, 8);
        detail.Controls.Add(legend, 0, 3);
        var restoreRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 8), BackColor = detailCard.BackColor };
        restore.Click += (_, _) => Run(() => { if (Selected is { } s) RestoreLayout(s); });
        prefer.Click += (_, _) => Run(SetPreferred);
        restoreRow.Controls.AddRange([restore, prefer]);
        detail.Controls.Add(restoreRow, 0, 4);
        var collectionRow = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = detailCard.BackColor };
        collectionRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        collectionRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        collectionRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        collectOffscreen.Click += (_, _) => Run(() =>
        {
            if (displayPending) throw new InvalidOperationException("屏幕配置正在变化，请稍后再操作。");
            if (Selected is not { } selected) return;
            var result = CollectionDialog.ShowDialog(this, store, CollectionProjection.FromSaved(selected));
            RefreshCollectionState();
            if (result is null) return;
            InvalidateAutoBackupCache();
            RefreshList(result.SavedLayoutId);
            SetStatus(result.Details);
        });
        undoCollection.Click += (_, _) => Run(() =>
        {
            if (displayPending) throw new InvalidOperationException("屏幕配置正在变化，请稍后再撤回。");
            var result = CollectionDialog.UndoLatest(DialogOwner, store);
            RefreshCollectionState();
            if (result is null) return;
            InvalidateAutoBackupCache();
            RefreshList(result.SavedLayoutId);
            SetStatus(result.Details);
            VaultDialog.Show(DialogOwner, result.Details, "撤回完成", DialogKind.Success);
        });
        undoHint.Margin = new Padding(6, 0, 0, 0);
        undoHint.Anchor = AnchorStyles.Left;
        collectionRow.Controls.AddRange([collectOffscreen, undoCollection, undoHint]);
        detail.Controls.Add(collectionRow, 0, 5);
        detailCard.Controls.Add(detail);
        workspace.Controls.Add(detailCard, 1, 0);
        return workspace;
    }

    private Control BuildPreferences()
    {
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Margin = new Padding(0, 10, 0, 0), BackColor = UiTheme.Background };
        autoBackup.CheckedChanged += (_, _) =>
        {
            if (!initialized || suppressToggleEvents) return;
            bool previous = settings.AutoBackup;
            settings.AutoBackup = autoBackup.Checked;
            if (!PersistSettings())
            {
                settings.AutoBackup = previous;
                autoBackupEnabled = previous;
                SetToggleSilently(autoBackup, previous);
                return;
            }
            autoBackupEnabled = settings.AutoBackup;
            SetStatus(autoBackup.Checked ? "已开启每 3 分钟自动备份。" : "已暂停自动备份；手动布局不受影响。");
        };
        autoRestore.CheckedChanged += (_, _) =>
        {
            if (!initialized || suppressToggleEvents) return;
            bool previous = settings.AutoRestore;
            settings.AutoRestore = autoRestore.Checked;
            if (!PersistSettings())
            {
                settings.AutoRestore = previous;
                SetToggleSilently(autoRestore, previous);
                return;
            }
            SetStatus(autoRestore.Checked ? "已开启：屏幕切换稳定后，仅恢复该组合已指定的默认布局。" : "已关闭屏幕切换自动恢复。");
        };
        startWithWindows.CheckedChanged += (_, _) =>
        {
            if (!initialized || suppressToggleEvents) return;
            bool wanted = startWithWindows.Checked;
            try
            {
                AutoStart.SetEnabled(wanted);
                SetStatus(wanted ? "已开启开机自启：登录后在通知区域运行。" : "已关闭开机自启。");
            }
            catch (Exception e)
            {
                Log("开机自启设置失败：" + e);
                SetStatus("开机自启设置未完成：" + e.Message);
                VaultDialog.Show(DialogOwner, e.Message, "开机自启", DialogKind.Warning);
            }
            finally
            {
                SetToggleSilently(startWithWindows, SafeAutoStartEnabled());
                UpdateAutostartHint();
            }
        };
        cacheButton.Click += (_, _) => Run(() => OpenFolder(string.IsNullOrEmpty(archivePath) ? store.RootPath : archivePath));
        exitButton.Click += (_, _) => ExitApp();
        cacheButton.Margin = new Padding(0, 2, 4, 0);
        exitButton.Margin = new Padding(0, 2, 18, 0);
        autostartHint.Visible = !isRenderPreview;
        autostartHint.Margin = new Padding(0, 11, 0, 0);
        bar.Controls.AddRange([autoBackup, autoRestore, startWithWindows, cacheButton, exitButton, autostartHint]);
        return bar;
    }

    private void BuildTray()
    {
        trayMenu = new TrayPopupMenu();
        trayMenu.CommandInvoked += ExecuteTrayCommand;
        tray.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || !CanUseTrayMenu()) return;
            UpdateRescueTrayMenu();
            trayMenu.ShowAt(Cursor.Position);
        };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) RequestShowWindow(); };
        UpdateRescueTrayMenu();
        tray.Visible = true;
    }

    private bool CanUseTrayMenu()
    {
        if (exiting) return false;
        if (FindVisibleModalDialog() is { } modal)
        {
            trayMenu?.Dismiss();
            modal.BringToFront();
            modal.Activate();
            return false;
        }
        if (!busy) return true;
        trayMenu?.Dismiss();
        RequestShowWindow();
        return false;
    }

    private void ExecuteTrayCommand(VaultCommand command)
    {
        // Recheck when a command is invoked: a modal loop may have started since the menu opened.
        if (!CanUseTrayMenu()) return;
        switch (command)
        {
            case VaultCommand.Open: RequestShowWindow(0); return;
            case VaultCommand.Guard: RequestShowWindow(1); return;
            // Let the popup finish dispatching mouse/keyboard input before disposing it.
            case VaultCommand.Exit: BeginInvoke(() => ExitApp()); return;
        }

        Run(() =>
        {
            switch (command)
            {
                case VaultCommand.Capture:
                    EnsureRescueSettingsLoadedForTray();
                    int count = rescueController.PositionGuard.CaptureCurrentBaseline("托盘菜单");
                    if (!Visible) ShowTrayTip("窗口基线已更新", $"已记录当前 {count} 个窗口的位置与大小。", ToolTipIcon.Info);
                    break;
                case VaultCommand.Restore:
                    EnsureRescueSettingsLoadedForTray();
                    var summary = rescueController.PositionGuard.RestoreDriftedWindows("托盘菜单", userInitiated: true);
                    if (!Visible)
                    {
                        string body = summary.Drifted == 0
                            ? "当前所有已记忆窗口均已对齐，无需归位。"
                            : $"已归位 {summary.Restored}/{summary.Drifted} 个漂移窗口。";
                        ShowTrayTip("窗口防漂移归位", body, ToolTipIcon.Info);
                    }
                    break;
                case VaultCommand.Undo:
                    var undo = rescueController.PositionGuard.UndoLastRestore();
                    if (!Visible && undo.Drifted > 0)
                        ShowTrayTip("已撤回窗口归位", $"已还原 {undo.Restored}/{undo.Drifted} 个窗口至归位前位置。", ToolTipIcon.Info);
                    break;
                case VaultCommand.Rescue:
                    EnsureRescueSettingsLoadedForTray();
                    rescueController.RescueAndRestoreAll("托盘菜单", userInitiated: true);
                    break;
                case VaultCommand.Save:
                    SaveCurrent(true);
                    break;
                case VaultCommand.DefaultLayout:
                    // While the tray instance still waits for the desktop, settings are not loaded yet;
                    // read them first instead of reporting "no default layout".
                    if (!initialized) settings = store.LoadSettings();
                    RestorePreferred(interactive: Visible);
                    break;
            }
        }, interactive: Visible);
    }

    private void EnsureRescueSettingsLoadedForTray()
    {
        if (initialized) return;
        settings = store.LoadSettings();
        autoBackupEnabled = settings.AutoBackup;
        rescueController.ApplySettings(settings.WindowRescue, applyHooksAndHotkey: false, settings.WindowPositionGuard);
    }
    #endregion

    #region Initialization
    internal void StartInTray()
    {
        // The application context has no MainForm, so Run will not force this window visible.
        startedInTray = true;
        _ = Handle;
        BeginInvoke(TryInitialize);
    }

    private void TryInitialize()
    {
        if (initialized) { initializationRetry.Stop(); return; }
        if (busy || IsDisposed) return;
        busy = true;
        lastUiStage = "initialize";
        initializationAttempts++;
        // Right after logon Explorer may not answer yet: keep the first capture error visible to the retry timer.
        bool requireDesktop = startedInTray && initializationAttempts <= MaxTrayDesktopWaits;
        try
        {
            Initialize(requireDesktop);
            initializationRetry.Stop();
            lastInitializationError = null;
            WriteRuntimeStatus(Visible ? "window" : "startup");
        }
        catch (Exception e)
        {
            if (lastInitializationError != e.Message)
            {
                Log("等待桌面就绪：" + e);
                lastInitializationError = e.Message;
            }
            SetStatus("正在等待桌面就绪，稍后自动重试：" + e.Message);
            initializationRetry.Start();
            WriteRuntimeStatus("startup-waiting-for-desktop");
        }
        finally
        {
            busy = false;
            lastUiStage = "idle";
            UpdateSelection();
            ProcessPendingExit();
        }
    }

    private void Initialize(bool requireDesktop)
    {
        settings = isRenderPreview ? new StoreSettings() : store.LoadSettings();
        autoBackupEnabled = settings.AutoBackup;
        suppressToggleEvents = true;
        try
        {
            autoBackup.Checked = settings.AutoBackup;
            autoRestore.Checked = settings.AutoRestore;
            startWithWindows.Checked = !isRenderPreview && SafeAutoStartEnabled();
        }
        finally { suppressToggleEvents = false; }
        if (isRenderPreview)
        {
            cacheNotice.Text = "隔离预览 · 使用示例数据，未访问桌面或自启设置。";
        }
        else
        {
            UpdateAutostartHint();
            StartRegistryArchive();
        }
        monitors = isRenderPreview ? CreateSyntheticPreviewMonitors() : NativeDesktop.GetMonitors();
        topology = LayoutStore.TopologyKey(monitors);
        UpdateCurrent();
        string? initialError = null;
        if (!isRenderPreview && !store.LoadAll().Any(s => s.Kind == "initial"))
        {
            try { store.Save("首次保护 · 当前桌面", NativeDesktop.Capture(), "initial"); }
            catch (Exception e) when (!requireDesktop) { initialError = e.Message; }
        }
        initialized = true;
        if (!isRenderPreview) backupTimer.Start();
        try
        {
            rescueController.ApplySettings(settings.WindowRescue, applyHooksAndHotkey: !isRenderPreview, settings.WindowPositionGuard);
            rescueController.ScanAll(updateCache: true);
            OnRescueStateChanged();
        }
        catch (Exception ex)
        {
            Log("初始化异常窗口守护失败：" + ex);
        }
        RefreshList();
        if (!isRenderPreview) RefreshCollectionState();
        var initWarnings = store.GetWarningsSnapshot();
        SetStatus(isRenderPreview
            ? "预览模式  ·  已载入双屏布局和窗口守护示例"
            : initialError != null ? "首次读取暂未完成，可稍后点击保存重试：" + initialError
            : initWarnings.Count > 0 ? string.Join("；", initWarnings)
            : pendingOperations.Count > 0 ? "发现没有正常结束的收纳操作，请查看顶部提醒。"
            : rescueController.CombinedAlertCount > 0 ? $"检测到 {rescueController.PositionGuard.DriftedCount} 个漂移窗口、{rescueController.AnomalyCount} 个异常窗口，可切换至“窗口守护与防漂移”一键处理。"
            : "已保护当前状态。接回双屏后，确认图标正确，再保存为“双屏布局”。");
    }

    private void StartRegistryArchive()
    {
        if (archiveTask != null) return;
        string root = store.RootPath;
        // Spawning reg.exe six times can take a while; never block the UI thread with it.
        archiveTask = Task.Run(() => RegistryArchive.EnsureInitialArchive(root));
        _ = CompleteArchiveAsync(archiveTask);
    }

    private async Task CompleteArchiveAsync(Task<string> task)
    {
        try
        {
            archivePath = await task;
            if (IsDisposed) return;
            bool hasRecoveredGrid;
            try { hasRecoveredGrid = HistoricalRecovery.FindFirstValidRecoveredPath(store.RootPath) is not null; }
            catch (Exception) { hasRecoveredGrid = false; }
            cacheNotice.Text = hasRecoveredGrid
                ? "已提取双屏网格候选，点击“双屏历史记录”查看；尚需确认是否为原先正确摆放。"
                : "Windows 原始缓存已备份；旧双屏布局是否仍在其中尚未确认。";
        }
        catch (Exception e)
        {
            Log("原始缓存备份失败：" + e);
            if (!IsDisposed) cacheNotice.Text = "原始缓存备份失败：" + e.Message;
        }
    }
    #endregion

    #region State refresh
    private IReadOnlyList<SavedLayout> ExampleLayouts()
    {
        var samples = new List<SavedLayout>();
        var date = new DateTimeOffset(2026, 6, 12, 14, 30, 0, TimeSpan.Zero).ToLocalTime();
        foreach (var (name, kind, count) in new[] { ("双屏工作区", "manual", 42), ("专注写作", "manual", 18),
            ("设计与演示", "manual", 28), ("首次保护", "initial", 32) })
        {
            var icons = Enumerable.Range(0, count).Select(i => new DesktopIcon($"demo-{i}", $"示例 {i+1}",
                54 + i % 6 * 108 + (i / 24 * 1600), (i < 12 ? -994 : 84) + (i % 12 / 6 * 110) + (i / 36 * 760))).ToList();
            samples.Add(new SavedLayout
            {
                Id = $"demo-{count}", Name = name, Kind = kind, CreatedAt = date.AddDays(-samples.Count),
                Snapshot = new DesktopSnapshot(icons, monitors, 48, 0) { GridSpacingX = 108, GridSpacingY = 110 }
            });
        }
        settings.PreferredLayouts[topology] = samples[0].Id;
        return samples;
    }

    private void RefreshList(string? selectId = null)
    {
        var previous = selectId ?? Selected?.Id;
        var all = isRenderPreview ? ExampleLayouts() : store.LoadAll();
        topologyKeys.Clear();
        var filtered = all.Where(x => showHistory.Checked || x.Kind is "manual" or "initial" or "historical-candidate").ToArray();
        layouts.BeginUpdate();
        layouts.Items.Clear();
        layouts.Items.AddRange(filtered);
        if (filtered.Length > 0) layouts.SelectedIndex = Math.Max(0, Array.FindIndex(filtered, x => x.Id == previous));
        layouts.EndUpdate();
        layoutCount.Text = showHistory.Checked ? $"{filtered.Length} 份（含备份）" : $"{filtered.Length} 份";
        UpdateSelection();
    }

    /// <summary>Single place that reads operation journals; UpdateSelection only uses these cached results.</summary>
    private void RefreshCollectionState()
    {
        try
        {
            collectionEngine.InvalidateCache();
            undoSummary = collectionEngine.GetLatestUndoSummary();
            pendingOperations = collectionEngine.FindUnfinishedOperations().OrderByDescending(op => op.CreatedAt).ToList();
        }
        catch (Exception e)
        {
            Log("读取收纳操作清单失败：" + e);
            undoSummary = null;
            pendingOperations = new();
        }
        UpdateBanner();
        UpdateSelection();
    }

    private void UpdateBanner()
    {
        var operation = pendingOperations.FirstOrDefault();
        banner.Visible = operation is not null;
        if (operation is null) return;
        bannerTitle.Text = pendingOperations.Count == 1 ? "有 1 个收纳操作没有正常结束" : $"有 {pendingOperations.Count} 个收纳操作没有正常结束（先处理最近一项）";
        bannerText.Text = $"“{Short(operation.SourceName, 40)}” · {StageText(operation.Stage)} · {operation.CreatedAt.LocalDateTime:MM-dd HH:mm} · 涉及 {operation.MoveCount} 项。" +
            "文件没有被删除；继续回滚会按存在性把它们安全移回原位置，不覆盖任何同名文件。";
        tips.SetToolTip(bannerText, (operation.Error ?? "") + "\n" + operation.OperationDirectory);
    }

    private static string StageText(string stage) => stage switch
    {
        "moving" => "移动文件时中断",
        "positioning" => "摆放图标时中断",
        "rolling-back" => "回滚时中断",
        "rollback-needs-attention" => "回滚需要检查",
        "undoing" => "撤回时中断",
        "undo-needs-attention" => "撤回需要检查",
        "corrupt-operation-journal" => "操作清单损坏",
        _ => stage
    };

    private void UpdateCurrent()
    {
        currentTitle.Text = $"当前连接 {monitors.Count} 块屏幕";
        currentDetail.Text = string.Join("     ", monitors.Select((m, i) =>
            $"屏幕 {i + 1} · {m.Width} × {m.Height} · {m.Dpi * 100 / 96}%{(m.Primary ? " · 主屏" : "")}"));
    }

    private void UpdateAutostartHint()
    {
        bool installed;
        try { installed = AutoStart.IsRunningFromInstalledPath; }
        catch (Exception) { installed = false; }
        string target = AutoStart.InstalledExecutablePath;
        if (installed)
        {
            autostartHint.Text = "已安装运行 · 自启指向本机程序目录";
            tips.SetToolTip(startWithWindows, "登录后以 --startup 静默启动到通知区域：\n" + target);
        }
        else
        {
            bool exists = File.Exists(target);
            autostartHint.Text = exists ? "便携运行 · 自启指向已安装的版本" : "便携运行 · 尚未安装，自启不可用";
            tips.SetToolTip(startWithWindows, (exists
                ? "当前程序不是从安装目录运行。开机自启只会启动安装目录中的版本（可能是旧版本）：\n"
                : "开机自启只指向稳定的安装目录，请先运行 install.ps1 安装到：\n") + target);
        }
        tips.SetToolTip(autostartHint, tips.GetToolTip(startWithWindows));
    }

    private void UpdateSelection()
    {
        var s = Selected;
        preview.Snapshot = s?.Snapshot;
        if (!busy)
        {
            foreach (var control in actionControls) control.Enabled = true;
        }
        undoCollection.Enabled = !busy && undoSummary is not null;
        undoHint.Text = undoSummary is { } undo
            ? $"可撤回：{Short(undo.SourceName, 22)} · {undo.CompletedAt.LocalDateTime:MM-dd HH:mm}"
            : pendingOperations.Count > 0 ? "有未结束的收纳，请先处理顶部提醒" : "暂无可撤回的收纳";
        renameButton.Enabled = exportButton.Enabled = deleteButton.Enabled = s != null && !busy;
        tips.SetToolTip(selectedTitle, s?.Name);
        prefer.Enabled = s != null && !busy && s.Kind is "manual" or "initial";
        collectOffscreen.Enabled = s != null && !busy;
        if (s == null)
        {
            restore.Enabled = false;
            selectedTitle.Text = "还没有布局";
            selectedInfo.Text = "点击“保存当前布局”，记录此刻的图标位置。";
            return;
        }
        selectedTitle.Text = s.Name;
        var matches = NativeDesktop.TopologyMatches(s.Snapshot.Monitors, monitors);
        var isDefault = settings.PreferredLayouts.GetValueOrDefault(TopologyKeyOf(s)) == s.Id;
        selectedInfo.Text = $"{s.Snapshot.Monitors.Count} 屏 · {s.Snapshot.Icons.Count} 个图标 · {s.Snapshot.IconSize}px · {s.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm}{(isDefault ? "  ·  默认布局" : "")}\n" +
            (matches ? "屏幕配置匹配，可以恢复。" : "屏幕配置不同，可按当前屏幕应用，并将外屏图标收纳。") +
            (s.Kind == "historical-candidate" ? "\n历史缓存候选，尚未确认是否为原先正确摆放。"
                : s.Kind is "automatic" or "before-restore" ? "\n备份记录会按数量自动清理；需要长期保留或设为默认时，请恢复后另存为正式布局。" : "");
        restore.Enabled = matches && !busy;
    }

    private string TopologyKeyOf(SavedLayout layout)
    {
        if (!topologyKeys.TryGetValue(layout.Id, out var key))
        {
            key = LayoutStore.TopologyKey(layout.Snapshot.Monitors);
            topologyKeys[layout.Id] = key;
        }
        return key;
    }

    private void SetBusyUi(bool isBusy)
    {
        if (!isBusy) return; // UpdateSelection restores per-selection enablement afterwards.
        foreach (var control in actionControls) control.Enabled = false;
    }
    #endregion

    #region Commands
    private void SaveCurrent(bool askName)
    {
        if (displayPending) throw new InvalidOperationException("屏幕配置正在变化，请等待约 8 秒稳定后再保存。");
        var snapshot = NativeDesktop.Capture();
        var name = $"{snapshot.Monitors.Count}屏布局 · {DateTime.Now:MM-dd HH:mm}";
        if (askName)
        {
            var input = UiTheme.PromptText(DialogOwner, "保存当前布局", "给这份布局起个名字", name);
            if (input == null) return;
            name = input;
        }
        var saved = store.Save(name, snapshot);
        InvalidateAutoBackupCache();
        monitors = snapshot.Monitors;
        topology = LayoutStore.TopologyKey(monitors);
        UpdateCurrent();
        RefreshList(saved.Id);
        SetStatus($"已保存“{saved.Name}”：{snapshot.Icons.Count} 个图标。手动布局会一直保留。");
    }

    /// <returns>The restore result, or null when the user declined.</returns>
    private RestoreResult? RestoreLayout(SavedLayout layout, bool interactive = true)
    {
        if (displayPending) throw new InvalidOperationException("屏幕配置正在变化，请等待稳定后再恢复。");
        if (layout.Kind == "historical-candidate")
        {
            if (!interactive) throw new InvalidOperationException("尚未确认的历史候选不能自动恢复，请先手动核对并保存为正式布局。");
            if (VaultDialog.Show(DialogOwner,
                    "这份布局来自 Windows 历史缓存，尚未确认是否为你原先的正确摆放。\n" + (layout.Notes ?? "") +
                    "\n\n继续尝试恢复？程序会先保存当前状态，以便撤销。",
                    "确认历史候选", DialogKind.Question, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes) return null;
        }
        var before = NativeDesktop.Capture();
        if (!NativeDesktop.TopologyMatches(layout.Snapshot.Monitors, before.Monitors))
            throw new InvalidOperationException("当前屏幕的数量、分辨率、主屏或相对位置与这份布局不同，请先恢复原来的屏幕配置。");
        // Preflight before writing the undo snapshot: a rejected restore leaves no extra backup and moves nothing.
        NativeDesktop.Restore(layout.Snapshot, verifyOnly: true, checkCollisions: interactive);
        var undo = store.Save("恢复前 · " + DateTime.Now.ToString("MM-dd HH:mm:ss"), before, "before-restore");
        var result = NativeDesktop.Restore(layout.Snapshot);
        InvalidateAutoBackupCache();
        RefreshList(Selected?.Id ?? layout.Id);
        SetStatus($"已核验到位 {result.Moved}/{result.Matched} 个；缺失 {result.Missing}，跳过 {result.Skipped}。撤销备份已保存。");
        if (result.Missing > 0 || result.Skipped > 0 || result.Moved < result.Matched)
        {
            if (interactive)
            {
                var detail = result.Details + $"\n\n恢复前的状态已保存为“{undo.Name}”，打开“显示自动备份和恢复前备份”即可找到。";
                VaultDialog.Show(DialogOwner, detail, "恢复结果", result.Moved < result.Matched ? DialogKind.Warning : DialogKind.Info);
            }
            else
            {
                // Background restores never open modal dialogs: they would steal focus and hold the busy flag.
                ShowTrayTip("自动恢复结果", result.Details, result.Moved < result.Matched ? ToolTipIcon.Warning : ToolTipIcon.Info);
            }
        }
        return result;
    }

    private void SetPreferred()
    {
        if (Selected is not { } s) return;
        if (s.Kind == "historical-candidate")
            throw new InvalidOperationException("历史候选需要先手动恢复并检查。确认摆放正确后，点击“保存当前布局”创建正式布局，再将它设为默认。");
        if (s.Kind is not ("manual" or "initial"))
            throw new InvalidOperationException("自动备份和恢复前备份会按数量定期清理，不能设为默认布局。请先恢复这份备份，确认无误后点击“保存当前布局”另存为正式布局，再设为默认。");
        settings.PreferredLayouts[TopologyKeyOf(s)] = s.Id;
        store.SaveSettings(settings);
        UpdateSelection();
        layouts.Invalidate();
        SetStatus($"“{s.Name}”已设为该屏幕组合的默认布局。" + (settings.AutoRestore ? "" : "需要自动恢复时，请打开下方“屏幕切换后恢复默认布局”。"));
    }

    private SavedLayout LoadPreferredLayout(string key)
    {
        if (!settings.PreferredLayouts.TryGetValue(key, out var id))
            throw new InvalidOperationException($"尚未为当前屏幕组合指定默认布局。请选择一份布局，点击“{prefer.Text}”。");
        var layout = store.LoadAll().FirstOrDefault(s => s.Id == id) ?? throw new InvalidOperationException("默认布局文件不存在，请重新指定。");
        if (layout.Kind == "historical-candidate") throw new InvalidOperationException("尚未确认的历史候选不能自动恢复，请先手动核对并保存为正式布局。");
        return layout;
    }

    private RestoreResult? RestorePreferred(bool interactive = true)
    {
        var key = LayoutStore.TopologyKey(NativeDesktop.GetMonitors());
        return RestoreLayout(LoadPreferredLayout(key), interactive);
    }

    private void InvalidateAutoBackupCache()
    {
        Interlocked.Increment(ref desktopMutationEpoch);
        lock (autoBackupCacheLock)
        {
            autoBackupCacheVersion++;
            lastAutoBackupSnapshot = null;
            lastAutoBackupTopology = null;
        }
    }

    /// <summary>
    /// Single-flight background STA automatic backup with epoch & cache-version verification:
    /// never blocks the UI thread with Shell COM calls, never holds the UI busy flag,
    /// and discards any snapshot captured concurrently with a user/display desktop mutation.
    /// </summary>
    private void StartBackgroundAutomaticBackup()
    {
        if (!initialized || !settings.AutoBackup || displayPending || pendingAutoRestoreKey != null || busy || exiting || isRenderPreview)
            return;
        if (Interlocked.CompareExchange(ref autoBackupRunning, 1, 0) != 0)
            return;

        string expectedTopology = topology;
        long startEpoch = Volatile.Read(ref desktopMutationEpoch);
        long startCacheVersion;
        lock (autoBackupCacheLock) startCacheVersion = autoBackupCacheVersion;
        autoBackupIdle.Reset();

        var thread = new Thread(() =>
        {
            try
            {
                if (exiting || IsDisposed || busy || !autoBackupEnabled || Volatile.Read(ref desktopMutationEpoch) != startEpoch)
                    return;
                DesktopSnapshot shot = NativeDesktop.Capture();
                if (exiting || IsDisposed || busy || !autoBackupEnabled || Volatile.Read(ref desktopMutationEpoch) != startEpoch)
                    return;

                string shotTopology = LayoutStore.TopologyKey(shot.Monitors);
                if (shotTopology != expectedTopology)
                {
                    MarshalToUi(() =>
                    {
                        if (!initialized || exiting || displayPending || Volatile.Read(ref desktopMutationEpoch) != startEpoch) return;
                        displayPending = true;
                        displayChangeObserved = true;
                        displayTimer.Stop();
                        displayTimer.Start();
                        SetStatus("检测到屏幕配置与记录不一致，等待 8 秒稳定后重新同步…");
                    });
                    return;
                }

                DesktopSnapshot? cached;
                lock (autoBackupCacheLock)
                {
                    cached = autoBackupCacheVersion == startCacheVersion
                        && StringComparer.Ordinal.Equals(lastAutoBackupTopology, shotTopology)
                        ? lastAutoBackupSnapshot
                        : null;
                }
                if (cached is null)
                {
                    SavedLayout? latest = store.LoadAll().FirstOrDefault(s =>
                        s.Kind == "automatic" && LayoutStore.TopologyKey(s.Snapshot.Monitors) == shotTopology);
                    cached = latest?.Snapshot;
                    lock (autoBackupCacheLock)
                    {
                        if (autoBackupCacheVersion == startCacheVersion)
                        {
                            lastAutoBackupTopology = shotTopology;
                            lastAutoBackupSnapshot = cached;
                        }
                    }
                }
                if (cached is not null && Equivalent(cached, shot)) return;

                // Confirm on the UI thread (bounded 1s) that no desktop mutation / display change / exit started during Capture().
                if (!VerifyAutoBackupCommitAllowedOnUi(startEpoch, shotTopology))
                    return;

                store.Save($"自动备份 · {shot.Monitors.Count}屏 · {DateTime.Now:MM-dd HH:mm}", shot, "automatic");
                lock (autoBackupCacheLock)
                {
                    if (autoBackupCacheVersion == startCacheVersion)
                    {
                        lastAutoBackupTopology = shotTopology;
                        lastAutoBackupSnapshot = shot;
                    }
                }

                string timeText = DateTime.Now.ToString("HH:mm");
                MarshalToUi(() =>
                {
                    lastUiStage = "auto-backup-ui";
                    try
                    {
                        if (showHistory.Checked) RefreshList();
                        SetStatus($"{timeText} 自动备份完成，最近 30 份自动备份独立保留。");
                    }
                    finally { lastUiStage = "idle"; }
                });
            }
            catch (Exception ex)
            {
                Log("后台自动备份未完成：" + ex);
                string message = ex.Message;
                MarshalToUi(() => SetStatus("后台自动备份暂未完成：" + message));
            }
            finally
            {
                Interlocked.Exchange(ref autoBackupRunning, 0);
                autoBackupIdle.Set();
            }
        })
        {
            IsBackground = true,
            Name = "DesktopLayoutVault-AutoBackup"
        };
        try
        {
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch
        {
            Interlocked.Exchange(ref autoBackupRunning, 0);
            autoBackupIdle.Set();
        }
    }

    private bool VerifyAutoBackupCommitAllowedOnUi(long startEpoch, string shotTopology)
    {
        if (exiting || IsDisposed || !IsHandleCreated) return false;
        try
        {
            bool allowed = false;
            IAsyncResult ar = BeginInvoke(() =>
            {
                allowed = !exiting && !IsDisposed && initialized && !busy && !displayPending
                    && pendingAutoRestoreKey is null && settings.AutoBackup
                    && Volatile.Read(ref desktopMutationEpoch) == startEpoch
                    && StringComparer.Ordinal.Equals(topology, shotTopology);
            });
            if (!ar.AsyncWaitHandle.WaitOne(1000)) return false;
            EndInvoke(ar);
            return allowed;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void MarshalToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                action();
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
    }

    private static bool Equivalent(DesktopSnapshot a, DesktopSnapshot b)
    {
        if (a.Icons.Count != b.Icons.Count || a.IconSize != b.IconSize || a.FolderFlags != b.FolderFlags
            || a.GridSpacingX != b.GridSpacingX || a.GridSpacingY != b.GridSpacingY) return false;
        var old = a.Icons.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        return b.Icons.All(i => old.TryGetValue(i.Id, out var p) && p.X == i.X && p.Y == i.Y && p.Name == i.Name);
    }

    private void DisplayChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                Interlocked.Increment(ref desktopMutationEpoch);
                Volatile.Write(ref watchdogSuppressUntilTick, Environment.TickCount64 + 10000);
                displayPending = true;
                displayChangeObserved = true;
                autoRestoreRetry.Stop();
                pendingAutoRestoreKey = null;
                autoRestoreAttempts = 0;
                displayTimer.Stop();
                displayTimer.Start();
                SetStatus("检测到屏幕变化，等待 8 秒稳定后检查已保存布局…");
            });
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private void OnDisplayStable()
    {
        displayPending = false;
        bool observed = displayChangeObserved;
        displayChangeObserved = false;
        monitors = NativeDesktop.GetMonitors();
        var newKey = LayoutStore.TopologyKey(monitors);
        bool changed = newKey != topology;
        UpdateCurrent();
        UpdateSelection();
        if (settings.AutoRestore && settings.PreferredLayouts.ContainsKey(newKey) && (changed || observed))
        {
            // A brief disconnect/reconnect inside the 8 s window ends with the same key but may still have
            // scrambled the icons, so an unchanged key is checked against the default layout instead of skipped.
            pendingAutoRestoreKey = newKey;
            pendingAutoRestoreNeedsDeviation = !changed;
            autoRestoreAttempts = 0;
            AttemptAutoRestore();
            return;
        }
        topology = newKey;
        if (changed)
        {
            InvalidateAutoBackupCache();
            SetStatus($"当前为 {monitors.Count} 屏配置。可选择匹配的布局手动恢复。");
            ShowTrayTip("屏幕配置已变化", "可打开布局保险箱，保存当前布局或恢复已有布局。", ToolTipIcon.Info);
        }
    }

    /// <summary>Background auto-restore. The known topology is committed only after success (or after the final retry).</summary>
    private void AttemptAutoRestore()
    {
        var key = pendingAutoRestoreKey;
        if (key is null) return;
        autoRestoreAttempts++;
        try
        {
            if (LayoutStore.TopologyKey(NativeDesktop.GetMonitors()) != key)
            {
                // Another display change is under way; its own notification restarts the flow.
                pendingAutoRestoreKey = null;
                return;
            }
            var layout = LoadPreferredLayout(key);
            if (pendingAutoRestoreNeedsDeviation)
            {
                var current = NativeDesktop.Capture();
                var actual = current.Icons.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
                bool deviates = layout.Snapshot.Icons.Any(i => actual.TryGetValue(i.Id, out var c) && (c.X != i.X || c.Y != i.Y));
                if (!deviates)
                {
                    CompleteAutoRestore(key, null);
                    return;
                }
            }
            var result = RestoreLayout(layout, interactive: false)
                ?? throw new InvalidOperationException("默认布局没有执行恢复。");
            // A deterministic partial result is final for this round: retrying would only write more
            // "before-restore" snapshots. RestoreLayout has already shown one notification for it.
            CompleteAutoRestore(key, result, notify: result.Moved >= result.Matched);
        }
        catch (Exception e)
        {
            // Only exceptions (Explorer not ready, display still settling) are treated as transient.
            Log($"自动恢复第 {autoRestoreAttempts} 次未完成：{e}");
            string message = OperationMessage(e);
            if (autoRestoreAttempts < MaxAutoRestoreAttempts)
            {
                SetStatus($"自动恢复暂未完成，3 秒后重试（{autoRestoreAttempts}/{MaxAutoRestoreAttempts - 1}）：{message}");
                autoRestoreRetry.Stop();
                autoRestoreRetry.Start();
                return;
            }
            // Give up without looping forever; the user is told and can restore manually.
            topology = key;
            pendingAutoRestoreKey = null;
            autoRestoreAttempts = 0;
            SetStatus("自动恢复未完成，已停止重试：" + message);
            ShowTrayTip("自动恢复未完成", "请打开布局保险箱手动检查并恢复。" + message, ToolTipIcon.Warning);
        }
    }

    private void CompleteAutoRestore(string key, RestoreResult? result, bool notify = true)
    {
        topology = key;
        pendingAutoRestoreKey = null;
        autoRestoreAttempts = 0;
        if (result is null)
        {
            SetStatus("屏幕已重新连接，图标仍与默认布局一致，无需恢复。");
            return;
        }
        if (notify) ShowTrayTip("屏幕切换处理完成", status.Text, ToolTipIcon.Info);
    }

    private void Rename()
    {
        if (Selected is not { } s) return;
        if (UiTheme.PromptText(DialogOwner, "重命名布局", "新的布局名称", s.Name) is not { } name) return;
        store.Rename(s.Id, name);
        RefreshList(s.Id);
        SetStatus("布局名称已更新。");
    }

    private void Export()
    {
        if (Selected is not { } s) return;
        using var dialog = new SaveFileDialog { Filter = "桌面布局文件 (*.json)|*.json", FileName = "桌面布局-" + s.CreatedAt.ToString("yyyyMMdd-HHmm") + ".json" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        store.Export(s, dialog.FileName);
        SetStatus("布局已导出，可另存到备份盘。");
    }

    private void Import()
    {
        using var dialog = new OpenFileDialog { Filter = "桌面布局文件 (*.json)|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var imported = store.Import(dialog.FileName);
        InvalidateAutoBackupCache();
        RefreshList(imported.Id);
        SetStatus("布局已作为新记录导入。");
    }

    private void Delete()
    {
        if (Selected is not { } s) return;
        if (VaultDialog.Show(DialogOwner, $"删除“{s.Name}”？\n此操作只删除这份布局文件，不会改动桌面。", "删除布局",
                DialogKind.Warning, MessageBoxButtons.YesNo, defaultToSecondButton: true) != DialogResult.Yes) return;
        store.Delete(s.Id);
        InvalidateAutoBackupCache();
        foreach (var key in settings.PreferredLayouts.Where(p => p.Value == s.Id).Select(p => p.Key).ToArray()) settings.PreferredLayouts.Remove(key);
        store.SaveSettings(settings);
        RefreshList();
        SetStatus("布局已删除。");
    }

    private bool PersistSettings()
    {
        // Saved directly (not through Run) so a busy moment can never silently drop the change.
        try
        {
            store.SaveSettings(settings);
            return true;
        }
        catch (Exception e)
        {
            Log("设置保存失败：" + e);
            SetStatus("设置保存失败，开关已恢复原状态：" + e.Message);
            return false;
        }
    }
    #endregion

    #region Infrastructure
    // NativeDesktop's grid preflight still quotes the legacy button caption.
    // Translate only the displayed message and keep the original exception in the log.
    private string OperationMessage(Exception error) =>
        error.Message.Replace("“应用当前屏幕并收纳外屏”", $"“{collectOffscreen.Text}”", StringComparison.Ordinal);

    private void Run(Action action, bool interactive = true)
    {
        if (busy) return;
        busy = true;
        Interlocked.Increment(ref desktopMutationEpoch);
        lastUiStage = interactive ? "user-action" : "background-action";
        UseWaitCursor = interactive;
        if (interactive) SetBusyUi(true);
        try { action(); }
        catch (Exception e)
        {
            string message = OperationMessage(e);
            SetStatus("操作未完成：" + message);
            Log(e.ToString());
            if (interactive) VaultDialog.Show(DialogOwner, message, "操作未完成", DialogKind.Warning);
            else ShowTrayTip("布局保险箱需要留意", message, ToolTipIcon.Warning);
        }
        finally
        {
            Interlocked.Increment(ref desktopMutationEpoch);
            busy = false;
            lastUiStage = "idle";
            UseWaitCursor = false;
            UpdateSelection();
            ProcessPendingExit();
        }
    }

    private void Log(string message) => store.AppendActivityLog(message);

    private void SetStatus(string text) => status.Text = text;

    private void ShowTrayTip(string title, string text, ToolTipIcon icon)
    {
        if (!tray.Visible) return;
        string body = string.IsNullOrWhiteSpace(text) ? title : text;
        if (body.Length > 240) body = body[..240] + "…";
        try { tray.ShowBalloonTip(4000, title, body, icon); }
        catch (Exception) { /* Notification failures must never break the guard itself. */ }
    }

    private static void SetToggleSilently(ToggleSwitch toggle, bool value)
    {
        if (toggle.Checked == value) return;
        if (toggle.FindForm() is MainForm form)
        {
            form.suppressToggleEvents = true;
            try { toggle.Checked = value; }
            finally { form.suppressToggleEvents = false; }
        }
        else toggle.Checked = value;
    }

    private static bool SafeAutoStartEnabled()
    {
        try { return AutoStart.IsEnabled(); }
        catch (Exception) { return false; }
    }

    private void RequestShowWindow(int? workspaceTab = null)
    {
        if (exiting || IsDisposed) return;
        if (workspaceTab is not null) pendingShowTab = workspaceTab;
        if (!IsHandleCreated)
        {
            int? tab = pendingShowTab;
            pendingShowTab = null;
            ShowWindow(tab);
            return;
        }
        if (showWindowPending) return;
        showWindowPending = true;
        try
        {
            BeginInvoke(() =>
            {
                showWindowPending = false;
                int? tab = pendingShowTab;
                pendingShowTab = null;
                ShowWindow(tab);
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            showWindowPending = false;
        }
    }

    private void ShowWindow(int? workspaceTab = null)
    {
        if (exiting || showingWindow || IsDisposed) return;
        showingWindow = true;
        lastUiStage = "show-window";
        try
        {
            bool tabChanged = workspaceTab is { } tab && tab != activeWorkspaceTab;
            if (tabChanged && workspaceTab is { } targetTab)
                SelectWorkspaceTab(targetTab);

            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            EnsureVisibleOnAnyScreen();

            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            if (activeWorkspaceTab == 1 && !tabChanged)
            {
                rescueUiRefreshTimer.Stop();
                rescuePanel.RefreshFromController();
            }

            Form? activeModal = FindVisibleModalDialog();
            if (activeModal is not null)
            {
                // Never bury an open standalone modal dialog beneath this disabled form (would look frozen/unclickable).
                Invalidate(true);
                Update();
                activeModal.BringToFront();
                activeModal.Activate();
            }
            else
            {
                BringToFront();
                Activate();
                Invalidate(true);
                Update();
                if (!isRenderPreview && activeWorkspaceTab == 1 && IsHandleCreated)
                {
                    // Refresh live window coordinates asynchronously right after the first frame paints.
                    BeginInvoke(() =>
                    {
                        if (IsDisposed || !Visible || activeWorkspaceTab != 1 || busy || FindVisibleModalDialog() is not null)
                            return;
                        rescueController.ScanAll(updateCache: false, stageUntracked: false);
                    });
                }
            }
        }
        finally
        {
            showingWindow = false;
            lastUiStage = "idle";
        }
    }

    private Form? FindVisibleModalDialog() =>
        Application.OpenForms.OfType<Form>().LastOrDefault(f => f != this && !f.IsDisposed && f.Modal && f.Visible);

    private void EnsureVisibleOnAnyScreen()
    {
        Screen[] screens = Screen.AllScreens;
        Rectangle primary = (Screen.PrimaryScreen ?? screens.FirstOrDefault())?.WorkingArea
            ?? new Rectangle(0, 0, 1280, 800);
        EnsureVisibleOnAnyScreen(screens.Select(s => s.WorkingArea).ToArray(), primary);
    }

    internal void EnsureVisibleOnAnyScreen(IReadOnlyList<Rectangle> areas, Rectangle primary)
    {
        var state = WindowState;
        Rectangle normal = state == FormWindowState.Normal ? Bounds : RestoreBounds;
        Rectangle? maximized = state == FormWindowState.Maximized ? Bounds : null;
        if (ComputeSafeVisibleBounds(normal, MinimumSize, areas, primary, maximized) is not { } adjusted) return;

        // A maximized HWND can be on-screen even though its restore rectangle was left on a disconnected display.
        if (state != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        Bounds = adjusted;
        if (state == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
    }

    /// <summary>
    /// Returns null when both normal and (if applicable) maximized bounds intersect a working area by >= 120x80px
    /// (preserving negative-coordinate secondary monitor positions); otherwise returns centered primary bounds.
    /// </summary>
    internal static Rectangle? ComputeSafeVisibleBounds(
        Rectangle current,
        Size minimumSize,
        IReadOnlyList<Rectangle> workingAreas,
        Rectangle primaryWorkingArea,
        Rectangle? maximizedBounds = null)
    {
        bool IsOnScreen(Rectangle bounds)
        {
            foreach (Rectangle area in workingAreas)
            {
                Rectangle overlap = Rectangle.Intersect(bounds, area);
                if (overlap.Width >= 120 && overlap.Height >= 80) return true;
            }
            return false;
        }
        if (IsOnScreen(current) && (!maximizedBounds.HasValue || IsOnScreen(maximizedBounds.Value))) return null;
        Rectangle work = primaryWorkingArea.Width > 0 && primaryWorkingArea.Height > 0
            ? primaryWorkingArea
            : new Rectangle(0, 0, 1280, 800);
        int w = Math.Min(Math.Max(minimumSize.Width, current.Width), Math.Max(320, work.Width));
        int h = Math.Min(Math.Max(minimumSize.Height, current.Height), Math.Max(240, work.Height));
        int x = work.Left + Math.Max(0, (work.Width - w) / 2);
        int y = work.Top + Math.Max(0, (work.Height - h) / 2);
        return new Rectangle(x, y, w, h);
    }

    private bool SaveAndApplyRescueSettings(WindowRescueSettings updated)
    {
        WindowRescueSettings previous = settings.WindowRescue.Clone();
        settings.WindowRescue = updated.Clone();
        if (!PersistSettings())
        {
            settings.WindowRescue = previous;
            return false;
        }
        rescueController.ApplySettings(settings.WindowRescue, applyHooksAndHotkey: !isRenderPreview, settings.WindowPositionGuard);
        OnRescueStateChanged();
        return true;
    }

    private bool SaveAndApplyPositionGuardSettings(WindowPositionGuardSettings updated)
    {
        WindowPositionGuardSettings previous = settings.WindowPositionGuard.Clone();
        settings.WindowPositionGuard = updated.Clone();
        if (!PersistSettings())
        {
            settings.WindowPositionGuard = previous;
            return false;
        }
        rescueController.ApplySettings(settings.WindowRescue, applyHooksAndHotkey: !isRenderPreview, settings.WindowPositionGuard);
        OnRescueStateChanged();
        return true;
    }

    private void OnRescueStateChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired && IsHandleCreated)
        {
            BeginInvoke(OnRescueStateChanged);
            return;
        }
        int anomalies = rescueController.AnomalyCount;
        int drifted = rescueController.PositionGuard.DriftedCount;
        int alerts = anomalies + drifted;
        string navText = alerts > 0 ? $"窗口守护与防漂移 ({alerts})" : "窗口守护与防漂移";
        bool navAlert = alerts > 0;
        if (!StringComparer.Ordinal.Equals(lastRescueNavText, navText) || lastRescueNavAlert != navAlert)
        {
            lastRescueNavText = navText;
            lastRescueNavAlert = navAlert;
            rescueNavTab.Text = navText;
            rescueNavTab.AlertBadge = navAlert;
            rescueNavTab.Parent?.PerformLayout();
        }

        WindowRescueSettings current = rescueController.Settings;
        WindowPositionGuardSettings guard = rescueController.PositionGuard.GuardSettings;
        HotkeyState hk = rescueController.CurrentHotkeyState;
        bool anyEnabled = current.Enabled || guard.Enabled;
        string? state = !anyEnabled ? "窗口守护已暂停"
            : rescueController.PositionGuard.IsDisplayOffOrLocked ? "窗口守护 · 息屏或锁屏中"
            : rescueController.IsGameModeActive ? "窗口守护 · 游戏静默中"
            : alerts == 0 ? $"窗口守护 · 已记忆 {rescueController.PositionGuard.TrackedCount} 窗"
            : null;
        var shortcut = hk.Status switch
        {
            HotkeyStatus.Conflict => ($"{hk.Hotkey}（冲突）", UiTheme.Danger),
            HotkeyStatus.Invalid => ("快捷键无效", UiTheme.Danger),
            HotkeyStatus.Error => ("快捷键注册失败", UiTheme.Danger),
            _ => (string.IsNullOrEmpty(hk.Hotkey) ? "未设快捷键" : hk.Hotkey, UiTheme.TextMuted)
        };
        if (state is not null) navGuardSummary.Set((state, UiTheme.TextMuted), shortcut);
        else navGuardSummary.Set(GuardSummary.Drift(drifted), GuardSummary.Anomalies(anomalies), shortcut);

        UpdateRescueTrayMenu();
        if (isRenderPreview && activeWorkspaceTab == 1)
        {
            rescuePanel.RefreshFromController();
        }
        else if (Visible && activeWorkspaceTab == 1)
        {
            rescueUiRefreshTimer.Stop();
            rescueUiRefreshTimer.Start();
        }
    }

    private void UpdateRescueTrayMenu()
    {
        if (trayMenu is null) return;
        var guard = rescueController.PositionGuard;
        var hk = rescueController.CurrentHotkeyState;
        trayMenu.UpdateStatus(guard.TrackedCount, guard.DriftedCount, rescueController.AnomalyCount,
            hk.Hotkey, guard.HasUndoBatch, rescueController.Settings.Enabled || guard.GuardSettings.Enabled,
            rescueController.IsGameModeActive, hk.Status, guard.IsDisplayOffOrLocked);
    }

    private WindowRescueController CreateRescueController(bool previewMode)
    {
        if (!previewMode)
            return new WindowRescueController(store, new Win32WindowSystem(), enableTimers: true);

        var previewMonitors = CreateSyntheticPreviewMonitors();
        var fake = new FakeWindowSystem { Monitors = previewMonitors };
        const nint mainStyle = (nint)(WindowRescueEvaluator.WsCaption | WindowRescueEvaluator.WsThickFrame);

        // 1. Weixin.exe -32000 invisible deadlock (Layer 1 anomaly)
        fake.Windows[0x1001] = new WindowInspectInfo(
            Handle: 0x1001, ProcessId: 12040, ProcessName: "Weixin", ClassName: "WeChatMainWndForPC",
            Title: "微信",
            WindowRect: new WinRect(-32000, -32000, -30880, -31240),
            NormalRect: new WinRect(-32000, -32000, -30880, -31240),
            ExtendedFrameRect: new WinRect(-32000, -32000, -30880, -31240),
            Style: mainStyle, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        // 2. Edge flat-bar collapse (Layer 1 anomaly)
        fake.Windows[0x1002] = new WindowInspectInfo(
            Handle: 0x1002, ProcessId: 18420, ProcessName: "msedge", ClassName: "Chrome_WidgetWin_1",
            Title: "任务看板 - Microsoft Edge",
            WindowRect: new WinRect(160, 120, 1440, 174),
            NormalRect: new WinRect(160, 120, 1440, 174),
            ExtendedFrameRect: new WinRect(160, 120, 1440, 174),
            Style: mainStyle, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        // 3. Chrome drifted down +360px after display sleep/wake (Layer 2 drift)
        fake.Windows[0x1003] = new WindowInspectInfo(
            Handle: 0x1003, ProcessId: 19240, ProcessName: "chrome", ClassName: "Chrome_WidgetWin_1",
            Title: "Antigravity 文档 - Google Chrome",
            WindowRect: new WinRect(160, 480, 1600, 1340),
            NormalRect: new WinRect(160, 480, 1600, 1340),
            ExtendedFrameRect: new WinRect(160, 480, 1600, 1340),
            Style: mainStyle, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        // 4. QQ drifted down +360px after display sleep/wake (Layer 2 drift)
        fake.Windows[0x1004] = new WindowInspectInfo(
            Handle: 0x1004, ProcessId: 15810, ProcessName: "QQ", ClassName: "TXGuiFoundation",
            Title: "QQ",
            WindowRect: new WinRect(1660, 500, 2460, 1220),
            NormalRect: new WinRect(1660, 500, 2460, 1220),
            ExtendedFrameRect: new WinRect(1660, 500, 2460, 1220),
            Style: mainStyle, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        // 5. VS Code aligned on top secondary monitor (0, -1080)
        fake.Windows[0x1005] = new WindowInspectInfo(
            Handle: 0x1005, ProcessId: 20512, ProcessName: "Code", ClassName: "Chrome_WidgetWin_1",
            Title: "desktop-layout-vault - Visual Studio Code",
            WindowRect: new WinRect(120, -980, 1760, -80),
            NormalRect: new WinRect(120, -980, 1760, -80),
            ExtendedFrameRect: new WinRect(120, -980, 1760, -80),
            Style: mainStyle, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        // 6. Whitelisted SAO Utils 2
        fake.Windows[0x1006] = new WindowInspectInfo(
            Handle: 0x1006, ProcessId: 9120, ProcessName: "SAO Utils 2", ClassName: "SAO_Launcher",
            Title: "SAO Utils 2",
            WindowRect: new WinRect(2472, 48, 2556, 460),
            NormalRect: new WinRect(2472, 48, 2556, 460),
            ExtendedFrameRect: new WinRect(2472, 48, 2556, 460),
            Style: 0, ExStyle: 0, ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true, IsIconic: false, IsZoomed: false, IsCloaked: false,
            HasOwner: false, IsChild: false, IsOwnProcess: false);

        var previewController = new WindowRescueController(store, fake, enableTimers: false);
        string topoKey = LayoutStore.TopologyKey(previewMonitors);
        DateTimeOffset now = DateTimeOffset.Now;

        var baselineEntries = new List<WindowPositionEntry>
        {
            new()
            {
                LastHandle = 0x1003, ProcessId = 19240, ProcessName = "chrome", ClassName = "Chrome_WidgetWin_1",
                Title = "Antigravity 文档 - Google Chrome",
                WindowRect = new WinRect(160, 120, 1600, 980), NormalRect = new WinRect(160, 120, 1600, 980),
                MonitorDevice = "\\\\.\\DISPLAY1", CapturedAt = now.AddMinutes(-25)
            },
            new()
            {
                LastHandle = 0x1004, ProcessId = 15810, ProcessName = "QQ", ClassName = "TXGuiFoundation",
                Title = "QQ",
                WindowRect = new WinRect(1660, 140, 2460, 860), NormalRect = new WinRect(1660, 140, 2460, 860),
                MonitorDevice = "\\\\.\\DISPLAY1", CapturedAt = now.AddMinutes(-25)
            },
            new()
            {
                LastHandle = 0x1005, ProcessId = 20512, ProcessName = "Code", ClassName = "Chrome_WidgetWin_1",
                Title = "desktop-layout-vault - Visual Studio Code",
                WindowRect = new WinRect(120, -980, 1760, -80), NormalRect = new WinRect(120, -980, 1760, -80),
                MonitorDevice = "\\\\.\\DISPLAY2", CapturedAt = now.AddMinutes(-25)
            }
        };

        var baseline = new TopologyBaseline
        {
            TopologyKey = topoKey, UpdatedAt = now.AddMinutes(-25), Monitors = previewMonitors, Windows = baselineEntries
        };
        var singlePrimaryMonitors = previewMonitors.Where(m => m.Primary).ToList();
        var presets = new List<WindowPositionPreset>
        {
            new()
            {
                Id = Guid.NewGuid().ToString("N"), Name = "双屏办公标准布局", TopologyKey = topoKey,
                CreatedAt = now.AddHours(-3), UpdatedAt = now.AddMinutes(-25), Monitors = previewMonitors, Windows = baselineEntries
            },
            new()
            {
                Id = Guid.NewGuid().ToString("N"), Name = "单屏追番休闲布局", TopologyKey = LayoutStore.TopologyKey(singlePrimaryMonitors),
                CreatedAt = now.AddDays(-1), UpdatedAt = now.AddHours(-12), Monitors = singlePrimaryMonitors, Windows = baselineEntries.Take(2).ToList()
            }
        };
        var previewUndo = new WindowUndoBatch(now.AddMinutes(-8), "显示器唤醒巡检 (1.5s)",
        [
            new WindowUndoItem(0x1005, 20512, "Code", "Chrome_WidgetWin_1", "desktop-layout-vault - Visual Studio Code",
                new WinRect(120, -620, 1760, 280), false, false, false)
        ]);
        previewController.PositionGuard.SeedPreviewState(baseline, presets, previewUndo);
        previewController.SeedHistoryForPreview(
        [
            new WindowRescueRecord(
                now.AddMinutes(-8), "显示器唤醒巡检 (1.5s)", "Code", "Chrome_WidgetWin_1", "Visual Studio Code",
                WindowAnomalyKind.PositionDrifted, new WinRect(120, -620, 1760, 280),
                new WinRect(120, -980, 1760, -80), WindowRescueOutcome.Rescued, "已归位至 (120,-980) 1640×900。"),
            new WindowRescueRecord(
                now.AddMinutes(-12), "休眠唤醒巡检 (1.5s)", "Weixin", "WeChatMainWndForPC", "微信",
                WindowAnomalyKind.DeadlockMinus32000, new WinRect(-32000, -32000, -30880, -31240),
                new WinRect(720, 320, 1840, 1080), WindowRescueOutcome.Rescued, "已安全召回至主屏工作区居中位置。"),
            new WindowRescueRecord(
                now.AddMinutes(-38), "激活拦截", "msedge", "Chrome_WidgetWin_1", "Microsoft Edge",
                WindowAnomalyKind.FlatBarCollapsed, new WinRect(180, 110, 1460, 162),
                new WinRect(180, 110, 1460, 1118), WindowRescueOutcome.Rescued, "已原地恢复浏览器窗口高度。")
        ]);
        return previewController;
    }

    private static List<MonitorState> CreateSyntheticPreviewMonitors() =>
    [
        new("\\\\.\\DISPLAY2", 0, -1080, 2560, 1080, false, 96) { WorkX = 0, WorkY = -1080, WorkWidth = 2560, WorkHeight = 1080 },
        new("\\\\.\\DISPLAY1", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 }
    ];

    internal void OpenFromExternal()
    {
        RequestShowWindow();
        WriteRuntimeStatus("opened-from-shortcut");
    }

    /// <summary>Graceful exit requested by the installer. Never interrupts a running operation and never opens a dialog.</summary>
    internal void ExitFromExternal()
    {
        if (IsDisposed) return;
        if (busy)
        {
            exitRequestedAt = DateTime.UtcNow;
            return;
        }
        ExitApp(external: true);
    }

    private void ProcessPendingExit()
    {
        if (busy || exitRequestedAt is not { } requested) return;
        exitRequestedAt = null;
        // Only honour a request that is still fresh: a long modal session should not end in a surprise exit.
        if (DateTime.UtcNow - requested < TimeSpan.FromSeconds(10) && IsHandleCreated && !IsDisposed)
            BeginInvoke(() => ExitApp(external: true));
    }

    private void WriteRuntimeStatus(string mode)
    {
        if (isRenderPreview) return;
        try
        {
            string json = System.Text.Json.JsonSerializer.Serialize(new
            {
                Mode = mode, ProcessId = Environment.ProcessId, Executable = Environment.ProcessPath,
                UpdatedAt = DateTimeOffset.Now, Initialized = initialized, WindowVisible = Visible,
                TrayVisible = tray.Visible, AutoStartEnabled = SafeAutoStartEnabled(),
                AutoBackupEnabled = settings.AutoBackup, AutoRestoreEnabled = settings.AutoRestore,
                UnfinishedCollections = pendingOperations.Count,
                WindowRescueEnabled = settings.WindowRescue.Enabled,
                WindowRescueHotkey = rescueController.CurrentHotkeyState.Hotkey,
                WindowRescueAnomalyCount = rescueController.AnomalyCount,
                PositionGuardEnabled = settings.WindowPositionGuard.Enabled,
                PositionGuardTrackedCount = rescueController.PositionGuard.TrackedCount,
                PositionGuardDriftedCount = rescueController.PositionGuard.DriftedCount
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            store.AsyncWriter.EnqueueText(Path.Combine(store.RootPath, "runtime-status.json"), json);
        }
        catch (Exception) { /* Diagnostic status must never prevent startup. */ }
    }

    private void OnUiWatchdogTick(object? _)
    {
        if (exiting || IsDisposed || !IsHandleCreated) return;
        if (Interlocked.Exchange(ref watchdogInTick, 1) != 0) return;
        try
        {
            if (exiting || IsDisposed || !IsHandleCreated) return;
            long now = Environment.TickCount64;
            long prevTick = Volatile.Read(ref lastWatchdogTick);
            Volatile.Write(ref lastWatchdogTick, now);

            // System Sleep / Modern Standby / power-resume exemption: avoid false alarms after sleep jumps.
            if ((prevTick != 0 && now - prevTick > 15000) || now < Volatile.Read(ref watchdogSuppressUntilTick))
            {
                Interlocked.Exchange(ref heartbeatPending, 0);
                Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
                return;
            }

            if (Volatile.Read(ref heartbeatPending) == 1)
            {
                long elapsed = now - Volatile.Read(ref lastHeartbeatTick);
                if (elapsed > 60000)
                {
                    Interlocked.Exchange(ref heartbeatPending, 0);
                    Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
                    return;
                }
                int misses = Interlocked.Increment(ref consecutiveMissedHeartbeats);
                if (misses >= 2 && elapsed >= 4000 && now - Volatile.Read(ref lastWatchdogAlertTick) >= 15000)
                {
                    Volatile.Write(ref lastWatchdogAlertTick, now);
                    Log($"[UI卡顿告警] UI 线程已连续 {misses} 次（{elapsed}ms）未响应心跳 | 最后阶段={lastUiStage} | Visible={uiVisible} | ActiveTab={activeWorkspaceTab}");
                }
                return;
            }

            Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
            Volatile.Write(ref lastHeartbeatTick, now);
            Interlocked.Exchange(ref heartbeatPending, 1);
            try
            {
                BeginInvoke(() =>
                {
                    Interlocked.Exchange(ref heartbeatPending, 0);
                    Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
                });
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                Interlocked.Exchange(ref heartbeatPending, 0);
                Interlocked.Exchange(ref consecutiveMissedHeartbeats, 0);
            }
        }
        finally
        {
            Interlocked.Exchange(ref watchdogInTick, 0);
        }
    }

    private static void OpenFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException("目录不存在：" + path);
        // Opening the folder itself avoids explorer.exe command-line parsing of spaces and commas.
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
    }

    private void ExitApp(bool external = false)
    {
        if (exiting) return;
        if (busy)
        {
            if (!external)
                VaultDialog.Show(DialogOwner, "正在处理布局，请先完成或关闭当前操作窗口，再退出程序。", "操作进行中", DialogKind.Info);
            return;
        }
        exiting = true;
        trayMenu?.Dismiss();
        try { archiveTask?.Wait(TimeSpan.FromMilliseconds(external ? 1200 : 5000)); }
        catch (AggregateException) { /* Already reported in the cache notice. */ }
        autoBackupIdle.Wait(external ? 600 : 1500);
        Close();
    }

    internal void RenderAndExit(string path)
    {
        if (!isRenderPreview) throw new InvalidOperationException("需要隔离预览窗口。");
        try
        {
            Show();
            if (!initialized) throw new InvalidOperationException(lastInitializationError ?? "预览初始化失败。");
            if (activeWorkspaceTab == 1) rescuePanel.RefreshFromController();
            SavePreviewPng(path);
            var report = new
            {
                Success = initialized, Size = new { Width, Height }, LayoutCount = layouts.Items.Count,
                ActiveTab = activeWorkspaceTab == 0 ? "layouts" : "window-rescue",
                ActiveRescueSubTab = rescuePanel.ActiveSubTabIndex,
                Current = currentTitle.Text + " " + currentDetail.Text, Selected = selectedTitle.Text, RestoreEnabled = restore.Enabled,
                CacheNotice = cacheNotice.Text, Status = status.Text, BannerVisible = banner.Visible,
                UnfinishedCollections = pendingOperations.Count, CanUndoCollection = undoSummary is not null,
                RescueAnomalyCount = rescueController.AnomalyCount,
                RescueMonitoredCount = rescueController.LastEvaluations.Count,
                RescueHotkey = rescueController.CurrentHotkeyState.Hotkey,
                RescueHotkeyStatus = rescueController.CurrentHotkeyState.Status.ToString(),
                PositionGuardTrackedCount = rescueController.PositionGuard.TrackedCount,
                PositionGuardDriftedCount = rescueController.PositionGuard.DriftedCount,
                PositionGuardPresetCount = rescueController.PositionGuard.Presets.Count,
                RealWindowsTouched = false, Rounded = Region != null, CornerRadius, CaptionHeight,
                Theme = "dark", DeviceDpi, UiTheme.PreviewScale
            };
            File.WriteAllText(Path.ChangeExtension(path, ".json"), System.Text.Json.JsonSerializer.Serialize(report,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        finally { ExitApp(); }
    }

    private static string Short(string? value, int length) =>
        string.IsNullOrEmpty(value) ? "" : value.Length > length ? value[..length] + "…" : value;

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            exiting = true;
            if (uiWatchdogTimer is not null)
            {
                using var watchdogDone = new ManualResetEvent(false);
                if (uiWatchdogTimer.Dispose(watchdogDone))
                    watchdogDone.WaitOne(250);
                uiWatchdogTimer = null;
            }
            autoBackupIdle.Wait(800);
            if (!isRenderPreview) SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            rescueController.StateChanged -= OnRescueStateChanged;
            rescueController.Dispose();
            store.FlushAsyncWrites(TimeSpan.FromMilliseconds(500));
            backupTimer.Dispose();
            displayTimer.Dispose();
            initializationRetry.Dispose();
            autoRestoreRetry.Dispose();
            rescueUiRefreshTimer.Dispose();
            tips.Dispose();
            tray.Visible = false;
            trayMenu?.Dispose();
            tray.Dispose();
        }
        base.Dispose(disposing);
    }
    #endregion

    #region Painting
    private void DrawLayout(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= layouts.Items.Count || layouts.Items[e.Index] is not SavedLayout s) return;
        var graphics = e.Graphics;
        using (var background = new SolidBrush(UiTheme.Card)) graphics.FillRectangle(background, e.Bounds);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        bool active = (e.State & DrawItemState.Selected) != 0;
        int pad = UiTheme.ScaleLogical(this, 3);
        var cardBounds = new RectangleF(e.Bounds.X + 1, e.Bounds.Y + pad, e.Bounds.Width - UiTheme.ScaleLogical(this, 6), e.Bounds.Height - pad * 2);
        if (active)
        {
            using var path = UiTheme.RoundedRect(cardBounds, UiTheme.ScaleLogical(this, 9));
            using (var fill = new SolidBrush(UiTheme.Surface)) graphics.FillPath(fill, path);
            using (var pen = new Pen(UiTheme.Blend(UiTheme.Border, UiTheme.Accent, 0.55F))) graphics.DrawPath(pen, path);
            using var bar = new SolidBrush(UiTheme.Accent);
            graphics.FillRectangle(bar, cardBounds.X + 1, cardBounds.Y + UiTheme.ScaleLogical(this, 12), UiTheme.ScaleLogical(this, 3), cardBounds.Height - UiTheme.ScaleLogical(this, 24));
        }
        else
        {
            using var divider = new Pen(UiTheme.Blend(UiTheme.Card, UiTheme.Border, 0.6F));
            graphics.DrawLine(divider, cardBounds.X + UiTheme.ScaleLogical(this, 12), cardBounds.Bottom + pad - 1, cardBounds.Right - UiTheme.ScaleLogical(this, 12), cardBounds.Bottom + pad - 1);
        }

        var (kindText, kindColor) = s.Kind switch
        {
            "automatic" => ("自动", UiTheme.TextMuted),
            "before-restore" => ("恢复前", UiTheme.Violet),
            "initial" => ("首次保护", UiTheme.Sky),
            "historical-candidate" => ("历史候选", UiTheme.Amber),
            _ => ("手动", UiTheme.Accent)
        };
        bool isDefault = settings.PreferredLayouts.GetValueOrDefault(TopologyKeyOf(s)) == s.Id;
        int left = (int)cardBounds.X + UiTheme.ScaleLogical(this, 14);
        int right = (int)cardBounds.Right - UiTheme.ScaleLogical(this, 10);
        int top = (int)cardBounds.Y + UiTheme.ScaleLogical(this, 9);
        Color surface = active ? UiTheme.Surface : UiTheme.Card;
        int badgeRight = right;
        badgeRight = DrawBadge(graphics, kindText, kindColor, surface, badgeRight, top);
        if (isDefault) badgeRight = DrawBadge(graphics, "★ 默认", UiTheme.Accent, surface, badgeRight - UiTheme.ScaleLogical(this, 6), top);
        var titleBounds = new Rectangle(left, top - UiTheme.ScaleLogical(this, 1), Math.Max(10, badgeRight - left - UiTheme.ScaleLogical(this, 8)), UiTheme.ScaleLogical(this, 24));
        var fonts = UiTheme.For(layouts);
        TextRenderer.DrawText(graphics, s.Name, fonts.BodyBold, titleBounds, UiTheme.Text,
            TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
        var meta = $"{s.Snapshot.Monitors.Count} 屏 · {s.Snapshot.Icons.Count} 个图标 · {s.CreatedAt.LocalDateTime:MM-dd HH:mm}";
        TextRenderer.DrawText(graphics, meta, fonts.Small,
            new Rectangle(left, top + UiTheme.ScaleLogical(this, 26), right - left, UiTheme.ScaleLogical(this, 20)), UiTheme.TextMuted,
            TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    /// <returns>The left edge of the drawn badge.</returns>
    private int DrawBadge(Graphics graphics, string text, Color color, Color surface, int right, int top)
    {
        var font = UiTheme.For(layouts).SmallBold;
        var size = TextRenderer.MeasureText(text, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        int width = size.Width + UiTheme.ScaleLogical(this, 14), height = UiTheme.ScaleLogical(this, 20);
        var bounds = new Rectangle(right - width, top, width, height);
        using (var path = UiTheme.RoundedRect(bounds, height / 2F))
        {
            using var fill = new SolidBrush(UiTheme.Blend(surface, color, 0.16F));
            graphics.FillPath(fill, path);
        }
        TextRenderer.DrawText(graphics, text, font, bounds, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        return bounds.Left;
    }
    #endregion
}

internal sealed class ScreenLegend : Control
{
    protected override void OnPaint(PaintEventArgs e)
    {
        int x = UiTheme.ScaleLogical(this, 3);
        var font = UiTheme.For(this).Small;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (var (color, text) in new[] { (UiTheme.Accent, "主屏"), (UiTheme.Violet, "副屏"), (UiTheme.Amber, "屏幕外") })
        {
            int d = UiTheme.ScaleLogical(this, 7);
            using var marker = new SolidBrush(color);
            e.Graphics.FillEllipse(marker, x, (Height - d) / 2, d, d);
            x += d * 2;
            var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(e.Graphics, text, font, new Rectangle(x, 0, Width - x, Height), UiTheme.TextMuted, flags);
            x += TextRenderer.MeasureText(text, font, Size.Empty, flags).Width + d * 3;
        }
        TextRenderer.DrawText(e.Graphics, "方点代表图标位置  ·  屏幕编号仅供示意", font, ClientRectangle,
            UiTheme.TextDim, TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
    }
}

internal sealed class LayoutPreview : Control
{
    private DesktopSnapshot? snapshot;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public DesktopSnapshot? Snapshot { get => snapshot; set { snapshot = value; Invalidate(); } }

    public LayoutPreview()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = UiTheme.Canvas;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 4 || Height <= 4) return;
        var graphics = e.Graphics;
        graphics.Clear(Parent?.BackColor ?? UiTheme.Card);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var canvas = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
        using (var canvasPath = UiTheme.RoundedRect(canvas, UiTheme.ScaleLogical(this, 10)))
        {
            using (var fill = new SolidBrush(UiTheme.Canvas)) graphics.FillPath(fill, canvasPath);
            var state = graphics.Save();
            graphics.SetClip(canvasPath);
            int step = Math.Max(8, UiTheme.ScaleLogical(this, 18));
            using (var dot = new SolidBrush(Color.FromArgb(0x1A, 0x24, 0x31)))
                for (int y = step / 2; y < Height; y += step)
                    for (int x = step / 2; x < Width; x += step)
                        graphics.FillRectangle(dot, x, y, 1.6F, 1.6F);
            graphics.Restore(state);
            using var border = new Pen(UiTheme.Blend(UiTheme.Canvas, UiTheme.Border, 0.8F));
            graphics.DrawPath(border, canvasPath);
        }
        if (snapshot == null || snapshot.Monitors.Count == 0)
        {
            TextRenderer.DrawText(graphics, "你的桌面布局将显示在这里", UiTheme.For(this).Body, ClientRectangle, UiTheme.TextDim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        double left = snapshot.Monitors.Min(m => (double)m.X), top = snapshot.Monitors.Min(m => (double)m.Y);
        double right = snapshot.Monitors.Max(m => (double)m.X + m.Width), bottom = snapshot.Monitors.Max(m => (double)m.Y + m.Height);
        int chipHeight = UiTheme.ScaleLogical(this, 20), chipGap = UiTheme.ScaleLogical(this, 6);
        // Monitor captions are drawn outside the frames (desktop icons start in the top-left corner),
        // so reserve a caption lane above and below the arrangement.
        double marginX = UiTheme.ScaleLogical(this, 26), marginY = UiTheme.ScaleLogical(this, 14) + chipHeight + chipGap;
        double scale = Math.Max(0.001, Math.Min((Width - marginX * 2) / (right - left), (Height - marginY * 2) / (bottom - top)));
        double ox = (Width - (right - left) * scale) / 2, oy = (Height - (bottom - top) * scale) / 2;
        RectangleF Map(double x, double y, double w, double h) =>
            new((float)(ox + (x - left) * scale), (float)(oy + (y - top) * scale), (float)(w * scale), (float)(h * scale));

        var frames = new RectangleF[snapshot.Monitors.Count];
        for (int index = 0; index < snapshot.Monitors.Count; index++)
        {
            var monitor = snapshot.Monitors[index];
            var rect = Map(monitor.X, monitor.Y, monitor.Width, monitor.Height);
            frames[index] = rect;
            Color edge = monitor.Primary ? UiTheme.Accent : UiTheme.Violet;
            float radius = Math.Min(UiTheme.ScaleLogical(this, 9), Math.Min(rect.Width, rect.Height) / 4F);
            using var path = UiTheme.RoundedRect(rect, radius);
            using (var fill = new LinearGradientBrush(new RectangleF(rect.X, rect.Y, Math.Max(1, rect.Width), Math.Max(1, rect.Height)),
                       Color.FromArgb(0x14, 0x1E, 0x2A), Color.FromArgb(0x0F, 0x16, 0x20), LinearGradientMode.Vertical))
                graphics.FillPath(fill, path);
            DrawGrid(graphics, monitor, rect, scale, path);
            using (var glow = new Pen(Color.FromArgb(45, edge), UiTheme.ScaleLogical(this, 4))) graphics.DrawPath(glow, path);
            using (var pen = new Pen(edge, 1.5F)) graphics.DrawPath(pen, path);
        }

        float cell = (float)Math.Clamp(snapshot.IconSize * scale * 0.6, 3, 11);
        // GetItemPosition is the top-left of the item cell; centre each mark on the icon image itself.
        double cellWidth = snapshot.GridSpacingX > 0 ? snapshot.GridSpacingX : snapshot.IconSize * 1.5;
        double centreX = cellWidth / 2, centreY = snapshot.IconSize / 2.0;
        foreach (var icon in snapshot.Icons)
        {
            // Same ownership rule as projection: strict containment first, then the largest icon-square overlap.
            var owner = NativeDesktop.FindOwnerMonitor(icon.X, icon.Y, snapshot.Monitors, snapshot.IconSize);
            Color color = owner is null ? UiTheme.Amber : owner.Primary ? UiTheme.Accent : UiTheme.Violet;
            var p = Map(icon.X + centreX, icon.Y + centreY, 0, 0);
            var square = new RectangleF(p.X - cell / 2F, p.Y - cell / 2F, cell, cell);
            using (var glow = new SolidBrush(Color.FromArgb(50, color))) graphics.FillRectangle(glow, RectangleF.Inflate(square, 2, 2));
            using var brush = new SolidBrush(color);
            graphics.FillRectangle(brush, square);
        }

        var placed = new List<RectangleF>();
        var chipFont = UiTheme.For(this).SmallBold;
        var canvasBounds = new RectangleF(UiTheme.ScaleLogical(this, 4), UiTheme.ScaleLogical(this, 4), Width - UiTheme.ScaleLogical(this, 8), Height - UiTheme.ScaleLogical(this, 8));
        for (int index = 0; index < snapshot.Monitors.Count; index++)
        {
            var monitor = snapshot.Monitors[index];
            var rect = frames[index];
            Color edge = monitor.Primary ? UiTheme.Accent : UiTheme.Violet;
            string text = $"{index + 1}{(monitor.Primary ? " · 主屏" : "")} · {monitor.Width}×{monitor.Height} · {monitor.Dpi * 100 / 96}%";
            var size = TextRenderer.MeasureText(text, chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
            float chipWidth = size.Width + UiTheme.ScaleLogical(this, 16);
            float chipX = Math.Max(canvasBounds.X, Math.Min(rect.X, canvasBounds.Right - chipWidth));
            // Prefer the lane above the frame, then below; only a frame boxed in on both sides falls back inside.
            var candidates = new[]
            {
                new RectangleF(chipX, rect.Y - chipGap - chipHeight, chipWidth, chipHeight),
                new RectangleF(chipX, rect.Bottom + chipGap, chipWidth, chipHeight),
                new RectangleF(Math.Max(rect.X, rect.Right - chipWidth - chipGap), rect.Bottom - chipHeight - chipGap, chipWidth, chipHeight)
            };
            var chip = candidates[^1];
            for (int c = 0; c < candidates.Length - 1; c++)
            {
                var candidate = candidates[c];
                bool fits = canvasBounds.Contains(candidate)
                    && !frames.Any(frame => RectangleF.Inflate(frame, 1, 1).IntersectsWith(candidate))
                    && !placed.Any(other => other.IntersectsWith(candidate));
                if (fits) { chip = candidate; break; }
            }
            placed.Add(chip);
            using (var path = UiTheme.RoundedRect(chip, chipHeight / 2F))
            {
                using var fill = new SolidBrush(Color.FromArgb(235, UiTheme.Blend(UiTheme.Canvas, edge, 0.2F)));
                graphics.FillPath(fill, path);
            }
            TextRenderer.DrawText(graphics, text, chipFont, Rectangle.Round(chip), edge,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        }
    }

    private void DrawGrid(Graphics graphics, MonitorState monitor, RectangleF rect, double scale, GraphicsPath clip)
    {
        if (snapshot is null || snapshot.GridSpacingX <= 0 || snapshot.GridSpacingY <= 0) return;
        double stepX = snapshot.GridSpacingX * scale, stepY = snapshot.GridSpacingY * scale;
        if (stepX < 7 || stepY < 7) return;
        var work = monitor.GetEffectiveWorkArea();
        var sample = snapshot.Icons.FirstOrDefault(i => work.Contains(i.X, i.Y));
        int phaseX = sample is null ? 0 : Mod(sample.X - work.X, snapshot.GridSpacingX);
        int phaseY = sample is null ? 0 : Mod(sample.Y - work.Y, snapshot.GridSpacingY);
        double startX = rect.X + (work.X - monitor.X + phaseX) * scale;
        double startY = rect.Y + (work.Y - monitor.Y + phaseY) * scale;
        var state = graphics.Save();
        graphics.SetClip(clip);
        using var pen = new Pen(Color.FromArgb(0x1C, 0x29, 0x38));
        for (double x = startX; x < rect.Right; x += stepX) graphics.DrawLine(pen, (float)x, rect.Y, (float)x, rect.Bottom);
        for (double y = startY; y < rect.Bottom; y += stepY) graphics.DrawLine(pen, rect.X, (float)y, rect.Right, (float)y);
        graphics.Restore(state);
    }

    private static int Mod(int value, int divisor) => (value % divisor + divisor) % divisor;
}

/// <summary>Top-level segmented tab button switching between Desktop Icon Layouts and Window Rescue.</summary>
internal sealed class TopNavTab : Control
{
    private bool selected;
    private bool alertBadge;
    private bool hot;

    private readonly VaultCommand icon;

    public TopNavTab(string text, VaultCommand icon)
    {
        this.icon = icon;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Text = text;
        Font = UiTheme.BodyBold;
        Cursor = Cursors.Hand;
        AutoSize = true;
        TabStop = true;
        Margin = new Padding(0, 0, 4, 0);
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Selected { get => selected; set { if (selected == value) return; selected = value; Invalidate(); } }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AlertBadge { get => alertBadge; set { if (alertBadge == value) return; alertBadge = value; Invalidate(); } }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var size = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine);
        return new Size(size.Width + UiTheme.ScaleLogical(this, 52), UiTheme.ScaleLogical(this, 36));
    }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Parent?.PerformLayout(); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty); base.OnKeyDown(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 4 || Height <= 4) return;
        Color parent = Parent?.BackColor ?? UiTheme.Card;
        e.Graphics.Clear(parent);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
        Color accent = alertBadge && !selected ? UiTheme.Amber : UiTheme.Accent;
        if (selected || hot)
        {
            using var path = UiTheme.RoundedRect(bounds, UiTheme.ScaleLogical(this, 10));
            Color fillCol = selected ? UiTheme.Blend(UiTheme.Surface, UiTheme.Accent, 0.22F) : UiTheme.Surface;
            using var fill = new SolidBrush(fillCol);
            e.Graphics.FillPath(fill, path);
            if (selected)
            {
                using var pen = new Pen(UiTheme.Blend(UiTheme.Border, UiTheme.Accent, 0.55F));
                e.Graphics.DrawPath(pen, path);
            }
        }
        Color textColor = selected ? UiTheme.AccentHover : alertBadge ? UiTheme.Amber : hot ? UiTheme.Text : UiTheme.TextMuted;
        int offset = UiTheme.ScaleLogical(this, 24);
        UiTheme.DrawCommandIcon(e.Graphics, icon, offset, Height / 2, UiTheme.ScaleLogical(this, 18), textColor);
        var label = new Rectangle(offset, 0, Width - offset, Height);
        TextRenderer.DrawText(e.Graphics, Text, Font, label, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        if (Focused && ShowFocusCues)
        {
            using var focus = UiTheme.RoundedRect(RectangleF.Inflate(bounds, -3, -3), UiTheme.ScaleLogical(this, 7));
            using var ring = new Pen(accent) { DashStyle = DashStyle.Dot };
            e.Graphics.DrawPath(ring, focus);
        }
        if (selected)
        {
            int barW = UiTheme.ScaleLogical(this, 30);
            using var bar = new SolidBrush(accent);
            e.Graphics.FillRectangle(bar, (Width - barW) / 2F, Height - UiTheme.ScaleLogical(this, 3), barW, UiTheme.ScaleLogical(this, 2));
        }
    }
}
