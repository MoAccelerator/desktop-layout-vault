using System.Text.Json;

namespace DesktopLayoutVault;

internal static class CollectionDialog
{
    public static CollectionResult? ShowDialog(IWin32Window? owner, LayoutStore store, CollectionPreset preset, string? renderPath = null)
    {
        if (renderPath != null)
        {
            RenderPreview(renderPath, preset);
            return null;
        }
        using var dialog = new CollectionWindow(store, preset);
        dialog.ShowDialog(owner);
        return dialog.Result;
    }

    // Render the same controls without constructing a file operation engine or querying Explorer.
    internal static void RenderPreview(string path, CollectionPreset? preset = null)
    {
        using var dialog = CreatePreviewWindow(preset);
        dialog.RenderOfflinePreview(path);
    }

    internal static ChromeForm CreatePreview() => CreatePreviewWindow(null);

    private static CollectionWindow CreatePreviewWindow(CollectionPreset? preset)
    {
        if (preset is null)
        {
            string[] items = ["项目草图", "设计规范.pdf", "素材清单.xlsx", "交付文件", "会议纪要.docx"];
            preset = new CollectionPreset("双屏工作区 · 示例", 48,
            [
                new("main", "屏幕 1 · 主屏 · 2560 × 1440", 2560, 1440, 96, true,
                    Enumerable.Range(1, 24).Select(i => new CollectionIcon($"item-{i}", $"项目 {i}", 32 + i / 10 * 96, 24 + i % 10 * 96)).ToList(), false),
                new("external", "屏幕 2 · 1920 × 1080", 1920, 1080, 96, false,
                    items.Select((name, i) => new CollectionIcon(name, name, 32, 24 + i * 96)).ToList(), false)
            ]);
        }
        var dialog = new CollectionWindow(null, preset);
        dialog.PrepareOfflinePreview();
        return dialog;
    }

    /// <summary>
    /// Confirms and undoes only the globally latest operation. When that record is not "completed"
    /// (undone, rolled back, interrupted or needing attention) nothing older is touched.
    /// </summary>
    public static CollectionResult? UndoLatest(IWin32Window? owner, LayoutStore store)
    {
        var engine = new OffscreenCollectionEngine(store);
        var summary = engine.GetLatestUndoSummary();
        if (summary is null)
        {
            var unfinished = engine.FindUnfinishedOperations();
            string message = unfinished.Count > 0
                ? $"有收纳操作没有正常结束：“{unfinished[0].SourceName}”（{DescribeStage(unfinished[0].Stage)}）。\n\n" +
                  "为避免越过它去改动更早的收纳，本次没有撤回任何内容。请先在主窗口顶部提醒中选择“继续回滚”，或检查后选择“已知晓，忽略”。"
                : "没有可以撤回的收纳。\n\n最近一次操作可能已经撤回或已自动回滚；程序不会越过它去撤回更早的收纳。";
            VaultDialog.Show(owner, message, "无法撤回", DialogKind.Info);
            return null;
        }
        bool restoreAll;
        using (var confirm = new UndoConfirmDialog(summary))
        {
            if (confirm.ShowDialog(owner) != DialogResult.OK) return null;
            restoreAll = confirm.RestoreAll;
        }
        using var progress = new OperationWindow("撤回上次收纳", "正在核对原路径、移回文件并恢复图标位置…", store,
            () => engine.UndoLatest(restoreAll));
        progress.ShowDialog(owner);
        return progress.Result;
    }

    /// <summary>Resumes an interrupted or attention-needing rollback after an explicit confirmation.</summary>
    public static CollectionResult? ResumeUnfinished(IWin32Window? owner, LayoutStore store, PendingCollectionOperation op)
    {
        ArgumentNullException.ThrowIfNull(op);
        bool restoreAll;
        using (var confirm = new ResumeConfirmDialog(op))
        {
            if (confirm.ShowDialog(owner) != DialogResult.OK) return null;
            restoreAll = confirm.RestoreAll;
        }
        var engine = new OffscreenCollectionEngine(store);
        using var progress = new OperationWindow("继续回滚", "正在安全移回剩余项目并恢复图标位置…", store,
            () => engine.ResumeRollback(op.Id, restoreAll));
        progress.ShowDialog(owner);
        return progress.Result;
    }

    internal static string DescribeStage(string stage) => stage switch
    {
        "moving" => "移动文件时中断",
        "positioning" => "摆放图标时中断",
        "rolling-back" => "回滚时中断",
        "rollback-needs-attention" => "回滚需要检查",
        "undoing" => "撤回时中断",
        "undo-needs-attention" => "撤回需要检查",
        "corrupt-operation-journal" => "操作清单损坏",
        "undone" => "已撤回",
        "rolled-back" => "已回滚",
        _ => stage
    };

    /// <param name="background">
    /// False for file operations: a foreground thread keeps the process alive until the move/rollback journal is settled.
    /// </param>
    private static Task<T> RunOnSta<T>(Func<T> action, bool background = true)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception e) { completion.SetException(e); }
        }) { IsBackground = background, Name = background ? "Desktop layout preview" : "Desktop layout file operation" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }

    /// <summary>Shared progress window for undo and resumed rollbacks; it cannot be closed while files are moving.</summary>
    internal sealed class OperationWindow : ChromeForm
    {
        private bool running;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public CollectionResult? Result { get; private set; }

        // Only a real operation registers Shown. Layout checks never queue an STA worker.
        internal static OperationWindow CreatePreview()
        {
            var dialog = new OperationWindow("撤回上次收纳", "正在核对原路径、移回文件并恢复图标位置…");
            dialog.PrepareOfflinePreview();
            return dialog;
        }

        public OperationWindow(string title, string message, LayoutStore store, Func<CollectionResult> work)
            : this(title, message)
        {
            running = true;
            FormClosing += (_, e) => { if (running) e.Cancel = true; };
            Shown += async (_, _) =>
            {
                if (IsDisposed || Disposing) return;
                try
                {
                    var result = await RunOnSta(work, background: false);
                    if (!IsDisposed && !Disposing) Result = result;
                }
                catch (Exception e)
                {
                    if (IsDisposed || Disposing) return;
                    store.AppendActivityLog(Text + "未完成：" + e);
                    running = false;
                    VaultDialog.Show(this, e.Message, Text + "未完成", DialogKind.Warning);
                }
                finally
                {
                    running = false;
                    if (!IsDisposed && !Disposing) Close();
                }
            };
        }

        private OperationWindow(string title, string message)
        {
            SuspendLayout();
            Text = title;
            ClientSize = new Size(562, 222);
            StartPosition = FormStartPosition.CenterParent;
            ControlBox = false;
            ShowInTaskbar = false;
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = UiTheme.Background,
                Padding = new Padding(26, 20, 26, 16), Margin = Padding.Empty
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.Controls.Add(UiTheme.MakeLabel("请保持程序运行", UiTheme.Subheading, UiTheme.Accent), 0, 0);
            var detail = UiTheme.MakeLabel(message, UiTheme.Body, UiTheme.Text);
            detail.Margin = new Padding(0, 6, 0, 0);
            root.Controls.Add(detail, 0, 1);
            root.Controls.Add(new ActivityBar { Dock = DockStyle.Top, Height = 8, Margin = new Padding(0, 16, 0, 0) }, 0, 2);
            var note = UiTheme.MakeLabel("操作完成前请勿关机或注销。\n完整清单保存在数据目录的 collection-operations 文件夹中。", UiTheme.Small, UiTheme.TextMuted);
            note.Margin = new Padding(0, 6, 0, 0);
            root.Controls.Add(note, 0, 3);
            Controls.Add(root);
            ResumeLayout(false);
            PerformLayout();
        }
    }

    /// <summary>Second confirmation for undo. Restoring every unrelated icon is opt-in.</summary>
    internal sealed class UndoConfirmDialog : ChromeForm
    {
        private readonly ToggleSwitch restoreAll = new("同时把其他图标恢复到收纳前位置");
        public bool RestoreAll => restoreAll.Checked;

        public UndoConfirmDialog(UndoSummary summary) : base()
        {
            SuspendLayout();
            Text = "确认撤回收纳";
            var facts = BuildConfirmation(this, restoreAll, new VaultButton("确认撤回", ButtonKind.Primary),
                "撤回最近一次收纳",
                "把这次收纳的文件移回原路径，并恢复这次改动过的图标位置。",
                "默认保留你后来调整的其他图标。打开后，收纳前记录的全部图标位置都会恢复。",
                "如果原路径有同名项目、文件已修改或原位置被占用，操作会停止并提示，不会覆盖。");
            AddFactRow(facts, 0, "完成时间", summary.CompletedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), UiTheme.Text);
            AddFactRow(facts, 1, "预设", summary.SourceName, UiTheme.Text);
            AddFactRow(facts, 2, "收纳文件夹", string.IsNullOrEmpty(summary.FolderPath) ? "（本次没有移动文件）" : summary.FolderPath, UiTheme.Text);
            AddFactRow(facts, 3, "移回项目", $"{summary.MoveCount} 项", UiTheme.Violet);
            AddFactRow(facts, 4, "受影响图标", $"{summary.AffectedIconCount} 个", UiTheme.Accent);
            AddFactRow(facts, 5, "操作清单", summary.OperationDirectory, UiTheme.TextMuted, small: true);
            ResumeLayout(false);
            PerformLayout();
        }
    }

    /// <summary>Confirmation for resuming a rollback; restoring unrelated icon positions is opt-in, as for undo.</summary>
    internal sealed class ResumeConfirmDialog : ChromeForm
    {
        private readonly ToggleSwitch restoreAll = new("同时把其他图标恢复到操作前位置");
        public bool RestoreAll => restoreAll.Checked;

        public ResumeConfirmDialog(PendingCollectionOperation op) : base()
        {
            SuspendLayout();
            Text = "继续回滚未完成的收纳";
            var facts = BuildConfirmation(this, restoreAll, new VaultButton("继续回滚", ButtonKind.Warning),
                "移回剩余项目",
                "把仍在收纳文件夹里的项目移回原路径，并恢复这次改动过的图标位置。",
                "默认只恢复本次摆放和移回的项目。打开后，操作前记录的全部图标位置都会恢复。",
                "如果原路径有同名项目或收纳内容已变化，程序会保留双方并提示，不会覆盖文件。");
            AddFactRow(facts, 0, "预设", op.SourceName, UiTheme.Text);
            AddFactRow(facts, 1, "状态", DescribeStage(op.Stage), UiTheme.Amber);
            AddFactRow(facts, 2, "开始时间", op.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), UiTheme.Text);
            AddFactRow(facts, 3, "收纳文件夹", string.IsNullOrEmpty(op.FolderPath) ? "（本次未创建）" : op.FolderPath, UiTheme.Text);
            AddFactRow(facts, 4, "涉及项目", $"{op.MoveCount} 项", UiTheme.Violet);
            AddFactRow(facts, 5, "操作清单", op.OperationDirectory, UiTheme.TextMuted, small: true);
            ResumeLayout(false);
            PerformLayout();
        }
    }

    private static TableLayoutPanel BuildConfirmation(ChromeForm dialog, ToggleSwitch restoreAll, VaultButton confirm,
        string heading, string description, string hintText, string warningText)
    {
        dialog.ClientSize = new Size(674, 522);
        dialog.StartPosition = FormStartPosition.CenterParent;
        dialog.ShowInTaskbar = false;
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, BackColor = UiTheme.Background,
            Padding = new Padding(24, 18, 24, 18), Margin = Padding.Empty
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(UiTheme.MakeLabel(heading, UiTheme.Heading, UiTheme.Text), 0, 0);
        var intro = UiTheme.MakeLabel(description, UiTheme.Body, UiTheme.TextMuted);
        intro.Margin = new Padding(0, 4, 0, 14);
        root.Controls.Add(intro, 0, 1);

        // Only the details scroll. Long paths must not displace the opt-in switch or commands.
        var card = new RoundedPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(18, 10, 10, 10), Margin = new Padding(0, 0, 0, 12),
            AccentStripe = confirm.Kind == ButtonKind.Warning ? UiTheme.Amber : UiTheme.Accent
        };
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = card.BackColor };
        UiTheme.UseDarkScrollbars(scroll);
        var facts = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 6,
            BackColor = card.BackColor, Margin = Padding.Empty
        };
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 104));
        facts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        scroll.Controls.Add(facts);
        card.Controls.Add(scroll);
        root.Controls.Add(card, 0, 2);

        restoreAll.Margin = Padding.Empty;
        root.Controls.Add(restoreAll, 0, 3);
        var hint = UiTheme.MakeLabel(hintText, UiTheme.Small, UiTheme.TextMuted);
        hint.Margin = new Padding(46, 3, 0, 16);
        root.Controls.Add(hint, 0, 4);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, AutoSize = true,
            BackColor = UiTheme.Background, Margin = Padding.Empty
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var warning = UiTheme.MakeLabel(warningText, UiTheme.Small, UiTheme.Amber);
        warning.MaximumSize = new Size(380, 0);
        warning.Anchor = AnchorStyles.Left;
        footer.Controls.Add(warning, 0, 0);
        var cancel = new VaultButton("取消") { DialogResult = DialogResult.Cancel };
        confirm.DialogResult = DialogResult.OK;
        confirm.Margin = Padding.Empty;
        footer.Controls.Add(cancel, 1, 0);
        footer.Controls.Add(confirm, 2, 0);
        root.Controls.Add(footer, 0, 5);
        dialog.Controls.Add(root);
        dialog.AcceptButton = confirm;
        dialog.CancelButton = cancel;
        dialog.ActiveControl = cancel;
        return facts;
    }

    private static void AddFactRow(TableLayoutPanel table, int row, string key, string value, Color valueColor, bool small = false)
    {
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var keyLabel = UiTheme.MakeLabel(key, UiTheme.SmallBold, UiTheme.TextMuted);
        keyLabel.Margin = new Padding(0, 6, 8, 5);
        var valueLabel = UiTheme.MakeLabel(value, small ? UiTheme.Small : UiTheme.Body, valueColor);
        valueLabel.MaximumSize = new Size(460, 0);
        valueLabel.Margin = new Padding(0, 4, 0, 4);
        table.Controls.Add(keyLabel, 0, row);
        table.Controls.Add(valueLabel, 1, row);
    }

    private sealed record MonitorChoice(MonitorState? Monitor, int Number)
    {
        public override string ToString() => Monitor is { } m
            ? $"当前屏幕 {Number} · {m.Width} × {m.Height} · {m.Dpi * 100 / 96}%{(m.Primary ? " · 主屏" : "")}" : "未连接 · 将此屏图标收纳到文件夹";
    }

    private sealed class StatTile : RoundedPanel
    {
        private readonly Label value;

        public StatTile(string caption, Color accent)
        {
            Dock = DockStyle.Fill;
            BackColor = UiTheme.Blend(UiTheme.Card, accent, 0.05F);
            BorderColor = UiTheme.Blend(UiTheme.Border, accent, 0.24F);
            Radius = 10;
            Padding = new Padding(12, 5, 12, 5);
            Margin = new Padding(0, 0, 10, 0);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = BackColor, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            value = UiTheme.MakeLabel("—", UiTheme.Heading, accent);
            value.Anchor = AnchorStyles.Right;
            var captionLabel = UiTheme.MakeLabel(caption, UiTheme.SmallBold, UiTheme.Text);
            captionLabel.Anchor = AnchorStyles.Left;
            layout.Controls.Add(captionLabel, 0, 0);
            layout.Controls.Add(value, 1, 0);
            Controls.Add(layout);
        }

        public void SetValue(int? number) => value.Text = number?.ToString() ?? "—";
    }

    private sealed class CollectionWindow : ChromeForm
    {
        private readonly LayoutStore? store;
        private readonly CollectionPreset preset;
        private readonly OffscreenCollectionEngine? engine;
        private readonly List<DarkComboBox> mappings = new();
        private readonly RoundedPanel folderFrame = new() { Dock = DockStyle.Fill, BackColor = UiTheme.Surface, Padding = new Padding(12, 8, 12, 6), Radius = 9, Margin = new Padding(0, 0, 0, 0) };
        private readonly TextBox folderName = new()
        {
            Text = "外屏图标收纳-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), Dock = DockStyle.Fill, MaxLength = 80,
            BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface, ForeColor = UiTheme.Text, Font = UiTheme.Body
        };
        private readonly Label destination = UiTheme.MakeLabel("", UiTheme.Small, UiTheme.TextMuted, autoSize: false);
        private readonly Label summary = UiTheme.MakeLabel("正在读取当前桌面…", UiTheme.Body, UiTheme.TextMuted, autoSize: false);
        private readonly StatTile placedTile = new("按预设摆放", UiTheme.Accent);
        private readonly StatTile collectedTile = new("移入文件夹", UiTheme.Violet);
        private readonly StatTile missingTile = new("不在桌面", UiTheme.TextMuted);
        private readonly StatTile skippedTile = new("无法收纳", UiTheme.Amber);
        private readonly TextBox notes = new()
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface,
            ForeColor = UiTheme.TextMuted, Font = UiTheme.Small, ScrollBars = ScrollBars.None, TabStop = false
        };
        private readonly ListView files = UiTheme.CreateListView(("项目", 240), ("类型", 90), ("原路径", 520));
        private readonly ListView issues = UiTheme.CreateListView(("项目", 240), ("状态", 100), ("原因", 520));
        private readonly DarkTabs tabs = new() { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        private readonly ActivityBar activity = new() { Dock = DockStyle.Top, Height = 6, Visible = false, Margin = new Padding(0, 0, 0, 8) };
        private readonly VaultButton apply = new("应用并收纳", ButtonKind.Primary);
        private readonly VaultButton refresh = new("刷新预览");
        private readonly VaultButton cancel = new("关闭", ButtonKind.Subtle);
        private int filesTab;
        private int issuesTab;
        private DesktopSnapshot before = new(new(), new(), 48, 0);
        private CollectionPlan? plan;
        private CancellationTokenSource? previewCts;
        private bool building = true;
        private bool executing;
        private bool dirty;
        private int previewVersion;

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public CollectionResult? Result { get; private set; }

        public CollectionWindow(LayoutStore? store, CollectionPreset preset)
            : base(resizable: true, minimize: true)
        {
            this.store = store;
            this.preset = preset;
            if (store != null) engine = new OffscreenCollectionEngine(store);
            SuspendLayout();
            Text = "按当前屏幕应用 · 收纳外屏图标";
            ClientSize = new Size(1040, 786);
            MinimumSize = new Size(910, 658);
            StartPosition = FormStartPosition.CenterParent;
            BuildUi();
            apply.Enabled = false;
            if (store != null)
            {
                building = false;
                // The first desktop read happens after the window is visible, off the UI thread.
                Shown += async (_, _) => await RefreshScreensAsync(suggest: true);
            }
            else ShowSample();
            FormClosing += (_, e) => { if (executing) e.Cancel = true; };
            FormClosed += (_, _) => { previewVersion++; CancelPreview(); };
            ResumeLayout(false);
            PerformLayout();
        }

        private void BuildUi()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 10, 20, 14), ColumnCount = 1, RowCount = 8, BackColor = UiTheme.Background, Margin = Padding.Empty };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54 + 40 * Math.Min(2, preset.Screens.Count)));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = UiTheme.Background, Margin = new Padding(0, 0, 0, 8) };
            heading.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var title = UiTheme.MakeLabel("核对屏幕与收纳项目", UiTheme.Heading, UiTheme.Text);
            title.Anchor = AnchorStyles.Left;
            heading.Controls.Add(title, 0, 0);
            var name = UiTheme.MakeLabel(preset.Name, UiTheme.Body, UiTheme.TextMuted, autoSize: false);
            name.Margin = new Padding(16, 0, 12, 0);
            name.Dock = DockStyle.Fill;
            name.TextAlign = ContentAlignment.MiddleLeft;
            name.AutoEllipsis = true;
            heading.Controls.Add(name, 1, 0);
            var totals = UiTheme.MakeLabel($"{preset.Screens.Count} 块屏幕  ·  {preset.Screens.Sum(s => s.Icons.Count)} 个图标", UiTheme.BodyBold, UiTheme.Accent);
            totals.Anchor = AnchorStyles.Right;
            heading.Controls.Add(totals, 2, 0);
            root.Controls.Add(heading, 0, 0);

            var mappingCard = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 10, 10, 8), Margin = new Padding(0, 0, 0, 10), AccentStripe = UiTheme.Accent };
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = mappingCard.BackColor };
            UiTheme.UseDarkScrollbars(scroll);
            var assignment = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = preset.Screens.Count + 1, BackColor = mappingCard.BackColor, Margin = Padding.Empty, Padding = new Padding(0, 0, 8, 0) };
            assignment.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            assignment.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            assignment.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
            assignment.Controls.Add(UiTheme.MakeLabel("预设中的屏幕", UiTheme.SmallBold, UiTheme.Accent), 0, 0);
            assignment.Controls.Add(UiTheme.MakeLabel("对应当前屏幕或收纳到文件夹", UiTheme.SmallBold, UiTheme.TextMuted), 1, 0);
            for (int index = 0; index < preset.Screens.Count; index++)
            {
                var screen = preset.Screens[index];
                assignment.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
                var label = UiTheme.MakeLabel(screen.IsGrid ? screen.Label : $"{screen.Label} · {screen.Icons.Count} 个图标", UiTheme.Body,
                    screen.Primary ? UiTheme.Text : UiTheme.Blend(UiTheme.Text, UiTheme.Violet, 0.35F), autoSize: false);
                label.Dock = DockStyle.Fill;
                label.TextAlign = ContentAlignment.MiddleLeft;
                label.AutoEllipsis = true;
                assignment.Controls.Add(label, 0, index + 1);
                var combo = new DarkComboBox { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
                combo.SelectedIndexChanged += (_, _) => { if (!building) _ = StartPreview(); };
                mappings.Add(combo);
                assignment.Controls.Add(combo, 1, index + 1);
            }
            scroll.Controls.Add(assignment);
            mappingCard.Controls.Add(scroll);
            root.Controls.Add(mappingCard, 0, 1);

            var folderCard = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(16, 9, 16, 7), Margin = new Padding(0, 0, 0, 10) };
            var folder = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = folderCard.BackColor, Margin = Padding.Empty };
            folder.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
            folder.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            folder.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            folder.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var folderLabel = UiTheme.MakeLabel("桌面收纳文件夹", UiTheme.BodyBold, UiTheme.Text);
            folderLabel.Anchor = AnchorStyles.Left;
            folder.Controls.Add(folderLabel, 0, 0);
            folderFrame.Controls.Add(folderName);
            folderName.Enter += (_, _) => folderFrame.BorderColor = UiTheme.Accent;
            folderName.Leave += (_, _) => folderFrame.BorderColor = UiTheme.Border;
            folderName.TextChanged += (_, _) =>
            {
                if (building) return;
                previewVersion++;
                CancelPreview();
                plan = null;
                dirty = true;
                apply.Enabled = false;
                destination.Text = "文件夹名称已修改，请点击“刷新预览”更新收纳清单。";
                destination.ForeColor = UiTheme.Amber;
            };
            folder.Controls.Add(folderFrame, 1, 0);
            destination.Dock = DockStyle.Fill;
            destination.AutoEllipsis = true;
            destination.TextAlign = ContentAlignment.MiddleLeft;
            folder.Controls.Add(destination, 0, 1);
            folder.SetColumnSpan(destination, 2);
            folderCard.Controls.Add(folder);
            root.Controls.Add(folderCard, 0, 2);

            var stats = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = UiTheme.Background, Margin = Padding.Empty };
            // Constrain the panels to the allocated strip instead of their default 100px height.
            stats.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            for (int i = 0; i < 4; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            skippedTile.Margin = Padding.Empty;
            stats.Controls.AddRange([placedTile, collectedTile, missingTile, skippedTile]);
            root.Controls.Add(stats, 0, 3);

            summary.Dock = DockStyle.Fill;
            summary.TextAlign = ContentAlignment.MiddleLeft;
            summary.AutoEllipsis = true;
            summary.Margin = new Padding(2, 2, 0, 4);
            root.Controls.Add(summary, 0, 4);

            filesTab = tabs.AddPage("将移入文件夹的项目", files);
            issuesTab = tabs.AddPage("不在桌面 / 无法收纳", issues);
            root.Controls.Add(tabs, 0, 5);

            var notesCard = new RoundedPanel { Dock = DockStyle.Fill, BackColor = UiTheme.Surface, Padding = new Padding(14, 7, 8, 7), Radius = 10, Margin = new Padding(0, 0, 0, 10) };
            notesCard.Controls.Add(notes);
            UiTheme.UseDarkScrollbars(notes);
            UiTheme.AutoScrollBars(notes);
            root.Controls.Add(notesCard, 0, 6);

            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, AutoSize = true, BackColor = UiTheme.Background, Margin = Padding.Empty };
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footer.Controls.Add(activity, 0, 0);
            footer.SetColumnSpan(activity, 2);
            var caution = UiTheme.MakeLabel("收纳会移动实际文件和文件夹，预设外的图标保持原位。完成后可在主窗口撤回。", UiTheme.Small, UiTheme.Amber, autoSize: false);
            caution.Dock = DockStyle.Fill;
            caution.TextAlign = ContentAlignment.MiddleLeft;
            caution.Margin = new Padding(0, 0, 12, 0);
            footer.Controls.Add(caution, 0, 1);
            var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = UiTheme.Background, Anchor = AnchorStyles.Right, Margin = Padding.Empty };
            refresh.Click += async (_, _) => await RefreshScreensAsync(suggest: false);
            apply.Click += async (_, _) => await ApplyAsync();
            cancel.Click += (_, _) => Close();
            cancel.Margin = Padding.Empty;
            actions.Controls.AddRange([refresh, apply, cancel]);
            footer.Controls.Add(actions, 1, 1);
            root.Controls.Add(footer, 0, 7);
            CancelButton = cancel;
        }

        private async Task RefreshScreensAsync(bool suggest)
        {
            if (executing || engine is null) return;
            int version = ++previewVersion;
            CancelPreview();
            plan = null;
            apply.Enabled = false;
            activity.Visible = true;
            SetSummary("正在读取当前屏幕与桌面…", UiTheme.TextMuted);
            DesktopSnapshot captured;
            try { captured = await RunOnSta(() => NativeDesktop.Capture()); }
            catch (Exception e)
            {
                if (IsDisposed || version != previewVersion) return;
                activity.Visible = false;
                // Stop here: the error stays visible instead of being replaced by a preview attempt.
                SetSummary("暂时无法读取桌面：" + e.Message, UiTheme.Amber);
                destination.Text = "尚未创建文件夹或移动任何项目。";
                return;
            }
            if (IsDisposed || version != previewVersion) return;
            before = captured;
            Dictionary<string, string?> suggested;
            try { suggested = CollectionProjection.SuggestMappings(preset, before.Monitors); }
            catch (Exception e)
            {
                activity.Visible = false;
                SetSummary("无法匹配当前屏幕：" + e.Message, UiTheme.Amber);
                return;
            }
            var previous = mappings.Select(combo => (combo.SelectedItem as MonitorChoice)?.Monitor?.Device).ToArray();
            building = true;
            try
            {
                for (int index = 0; index < mappings.Count; index++)
                {
                    var combo = mappings[index];
                    combo.BeginUpdate();
                    combo.Items.Clear();
                    combo.Items.Add(new MonitorChoice(null, 0));
                    for (int current = 0; current < before.Monitors.Count; current++) combo.Items.Add(new MonitorChoice(before.Monitors[current], current + 1));
                    string? wanted = suggest ? suggested.GetValueOrDefault(preset.Screens[index].Key) : previous[index];
                    combo.SelectedIndex = Enumerable.Range(1, before.Monitors.Count)
                        .FirstOrDefault(i => combo.Items[i] is MonitorChoice choice
                            && string.Equals(choice.Monitor?.Device, wanted, StringComparison.OrdinalIgnoreCase));
                    combo.EndUpdate();
                }
            }
            finally { building = false; }
            await StartPreview(captured);
        }

        private Task StartPreview(DesktopSnapshot? captured = null)
        {
            // Cancel the superseded preview so quick mapping changes never pile up hashing threads.
            CancelPreview();
            var cts = new CancellationTokenSource();
            previewCts = cts;
            return BuildPreviewAsync(captured, cts.Token);
        }

        private async Task BuildPreviewAsync(DesktopSnapshot? captured, CancellationToken token)
        {
            if (building || executing || engine is null) return;
            int version = ++previewVersion;
            plan = null;
            files.Items.Clear();
            issues.Items.Clear();
            apply.Enabled = false;
            SetStats(null);
            activity.Visible = true;
            SetSummary("正在核对收纳项目与目标网格…", UiTheme.TextMuted);
            var mapping = preset.Screens
                .Select((screen, index) => (screen.Key, Current: (mappings[index].SelectedItem as MonitorChoice)?.Monitor))
                .ToDictionary(pair => pair.Key, pair => pair.Current);
            string requestedFolder = folderName.Text.Trim();
            int? sourceIconSize = preset.IconSize > 0 ? preset.IconSize : null;
            try
            {
                if (mapping.Values.All(monitor => monitor == null))
                    throw new InvalidOperationException("请至少为一块预设屏幕选择对应的当前屏幕，再收纳其他未连接屏幕的图标。");
                var prepared = await RunOnSta(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var snapshot = captured ?? NativeDesktop.Capture();
                    var projection = CollectionProjection.Project(preset, mapping, snapshot, NativeDesktop.GetGridSpacing());
                    token.ThrowIfCancellationRequested();
                    var preparedPlan = engine.Prepare(preset.Name, snapshot, projection.VisibleTargets, projection.OffscreenIcons,
                        requestedFolder, sourceIconSize, cancellationToken: token);
                    return (Snapshot: snapshot, Projection: projection, Plan: preparedPlan);
                });
                if (IsDisposed || Disposing || previewVersion != version || token.IsCancellationRequested) return;
                before = prepared.Snapshot;
                plan = prepared.Plan;
                plan.SourcePresetJson = preset.OriginalJson ?? JsonSerializer.Serialize(preset, new JsonSerializerOptions { WriteIndented = true });
                ShowPlan(plan, prepared.Projection.Warnings);
                dirty = false;
            }
            catch (OperationCanceledException) { /* Superseded by a newer preview. */ }
            catch (Exception e)
            {
                if (IsDisposed || Disposing || previewVersion != version) return;
                plan = null;
                SetSummary("暂时无法应用：" + e.Message, UiTheme.Amber);
                notes.Text = "请核对屏幕对应关系，并检查分辨率、缩放和图标大小。修改后点击“刷新预览”。";
                destination.ForeColor = UiTheme.TextMuted;
                destination.Text = "尚未创建文件夹或移动任何项目。";
            }
            finally
            {
                if (!IsDisposed && previewVersion == version) activity.Visible = false;
            }
        }

        private void ShowSample()
        {
            var main = preset.Screens.FirstOrDefault(s => s.Primary) ?? preset.Screens[0];
            var monitor = new MonitorState("DEMO", 0, 0, main.Width, main.Height, true, main.Dpi);
            before = new DesktopSnapshot([], [monitor], 48, 0) { GridSpacingX = 96, GridSpacingY = 96 };
            folderName.Text = "外屏图标收纳-示例";
            plan = new CollectionPlan { FolderPath = @"示例桌面\" + folderName.Text };
            for (int i = 0; i < mappings.Count; i++)
            {
                var screen = preset.Screens[i];
                mappings[i].Items.Add(new MonitorChoice(null, 0));
                mappings[i].Items.Add(new MonitorChoice(monitor, 1));
                mappings[i].SelectedIndex = screen == main ? 1 : 0;
                foreach (var item in screen.Icons)
                {
                    if (screen == main)
                        plan.VisibleTargets.Add(new DesktopIcon(item.Id, item.Name, (int)item.X, (int)item.Y));
                    else
                        plan.Moves.Add(new CollectionMove { Source = @"示例桌面\" + item.Name, IsDirectory = !Path.HasExtension(item.Name) });
                }
            }
            ShowPlan(plan, ["本图使用模拟桌面，未读取或移动任何桌面项目。"]);
        }

        private void ShowPlan(CollectionPlan plan, IReadOnlyList<string> warnings)
        {
            files.BeginUpdate();
            foreach (var move in plan.Moves)
                files.Items.Add(new ListViewItem([Path.GetFileName(move.Source), move.IsDirectory ? "文件夹" : "文件", move.Source]));
            files.EndUpdate();
            issues.BeginUpdate();
            foreach (var item in plan.MissingIcons) issues.Items.Add(new ListViewItem([item.Name, "不在桌面", item.Reason]));
            foreach (var item in plan.SkippedIcons) issues.Items.Add(new ListViewItem([item.Name, "未收纳", item.Reason]));
            issues.EndUpdate();
            UiTheme.FitLastColumn(files);
            UiTheme.FitLastColumn(issues);
            tabs.SetTitle(filesTab, $"将移入文件夹的项目 · {plan.Moves.Count}");
            tabs.SetTitle(issuesTab, $"不在桌面 / 无法收纳 · {plan.MissingIcons.Count + plan.SkippedIcons.Count}");
            SetStats(plan);
            string choices = string.Join("   /   ", mappings.Take(3).Select((combo, index) =>
                $"预设屏幕 {index + 1} → " + (combo.SelectedItem is MonitorChoice { Monitor: not null } choice ? $"当前屏幕 {choice.Number}" : "收纳")))
                + (mappings.Count > 3 ? $"   /   另 {mappings.Count - 3} 屏见上方" : "");
            SetSummary(choices, UiTheme.Text);
            destination.ForeColor = UiTheme.TextMuted;
            destination.Text = plan.Moves.Count == 0 ? "本次没有需要移动的项目，不会创建空文件夹。" : "目标：" + plan.FolderPath;
            notes.Text = (warnings.Count == 0 ? "" : string.Join("\r\n", warnings) + "\r\n")
                + "应用前会保存当前布局、完整预设和逐项文件原路径。完成后可在主窗口点击“撤回上次收纳”。\r\n"
                + (plan.MissingIcons.Count > 0 ? "不在桌面的图标可能已被收纳、改名或移走，本次不会再次移动。\r\n" : "")
                + (string.IsNullOrWhiteSpace(preset.Notes) ? "" : preset.Notes);
            apply.Text = plan.Moves.Count > 0 ? "应用并收纳" : "应用当前屏幕布局";
            apply.Enabled = plan.VisibleTargets.Count > 0 || plan.Moves.Count > 0;
        }

        private async Task ApplyAsync()
        {
            if (executing || dirty || plan == null || !apply.Enabled || engine is null || store is null) return;
            var current = plan;
            CancelPreview();
            executing = true;
            SetInputsEnabled(false);
            UseWaitCursor = true;
            activity.Visible = true;
            SetSummary("正在备份、应用布局并核验文件，请保持程序运行…", UiTheme.Accent);
            try
            {
                Result = await RunOnSta(() => engine.Execute(current), background: false);
                executing = false;
                activity.Visible = false;
                UseWaitCursor = false;
                VaultDialog.Show(this, Result.Details + "\n\n操作备份与文件原路径清单：\n" + Result.OperationDirectory, "应用完成", DialogKind.Success);
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception e)
            {
                executing = false;
                activity.Visible = false;
                UseWaitCursor = false;
                store.AppendActivityLog("应用并收纳未完成：" + e);
                VaultDialog.Show(this, e.Message, "操作未完成", DialogKind.Warning);
                SetInputsEnabled(true);
                await RefreshScreensAsync(suggest: false);
            }
            finally
            {
                executing = false;
                UseWaitCursor = false;
                if (!IsDisposed && Result is null) SetInputsEnabled(true);
            }
        }

        private void SetInputsEnabled(bool enabled)
        {
            refresh.Enabled = cancel.Enabled = folderName.Enabled = enabled;
            foreach (var mapping in mappings) mapping.Enabled = enabled;
            apply.Enabled = enabled && !dirty && plan is { } p && (p.VisibleTargets.Count > 0 || p.Moves.Count > 0);
        }

        private void SetStats(CollectionPlan? value)
        {
            placedTile.SetValue(value?.VisibleTargets.Count);
            collectedTile.SetValue(value?.Moves.Count);
            missingTile.SetValue(value?.MissingIcons.Count);
            skippedTile.SetValue(value?.SkippedIcons.Count);
        }

        private void SetSummary(string text, Color color)
        {
            summary.Text = text;
            summary.ForeColor = color;
        }

        internal void RenderOfflinePreview(string path)
        {
            try
            {
                Show();
                UiTheme.FitLastColumn(files);
                SavePreviewPng(path);
                File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
                {
                    Success = true, CornerRadius, Rounded = Region != null, RealWindowsTouched = false,
                    Preset = preset.Name, Screens = preset.Screens.Count, Prepared = plan != null, CanApply = apply.Enabled,
                    VisibleTargets = plan?.VisibleTargets.Count, FilesToCollect = plan?.Moves.Count,
                    Mappings = mappings.Select((combo, index) => new { Source = preset.Screens[index].Label, Selection = combo.SelectedItem?.ToString() }),
                    Missing = plan?.MissingIcons.Count, Skipped = plan?.SkippedIcons.Count,
                    CurrentGridSpacing = new { X = before.GridSpacingX, Y = before.GridSpacingY },
                    ProjectedRows = plan?.VisibleTargets.Select(icon => icon.Y).Distinct().Order().ToArray(),
                    Summary = summary.Text, Notes = notes.Text, Theme = "dark", DeviceDpi,
                    UiTheme.PreviewScale, Width, Height, SyntheticDesktop = true, DesktopMutated = false
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception exception)
            {
                Environment.ExitCode = 1;
                try { File.WriteAllText(path + ".error.txt", exception.ToString()); } catch { /* Diagnostics only. */ }
            }
            finally { Close(); }
        }

        /// <summary>Cancels and releases the current preview token source (workers only poll the token, never register on it).</summary>
        private void CancelPreview()
        {
            var cts = previewCts;
            previewCts = null;
            if (cts is null) return;
            cts.Cancel();
            cts.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) CancelPreview();
            base.Dispose(disposing);
        }
    }
}
