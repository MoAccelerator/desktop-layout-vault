using System.Drawing.Drawing2D;
using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>Outcome of the recovered-grid window: a pending candidate, or the layout saved by a completed collection.</summary>
public sealed record RecoveryDialogResult(SavedLayout Layout, bool FromCollection);

/// <summary>Inspects recovered local grid coordinates. This window itself never restores or moves desktop icons.</summary>
public static class HistoricalRecovery
{
    private const int MaxRecordBytes = 16 * 1024 * 1024;

    public static SavedLayout? ShowDialog(IWin32Window? owner, LayoutStore store, string? renderPath = null) =>
        ShowDialogWithOutcome(owner, store, renderPath)?.Layout;

    public static RecoveryDialogResult? ShowDialogWithOutcome(IWin32Window? owner, LayoutStore store, string? renderPath = null)
    {
        if (renderPath is not null)
        {
            RenderPreview(renderPath);
            return null;
        }
        ArgumentNullException.ThrowIfNull(store);
        var records = LoadValidRecords(store.RootPath, out int rejected);
        if (records.Count == 0)
            throw new InvalidOperationException(rejected > 0
                ? $"recovered-layouts 中有 {rejected} 个文件未通过历史网格校验，暂无可预览的记录。原始 Windows 缓存备份仍保留在数据目录中。"
                : "还没有可预览的历史网格记录。原始 Windows 缓存备份仍保留在数据目录中。");
        using var dialog = new RecoveryDialog(store, records);
        dialog.ShowDialog(owner);
        return dialog.Outcome;
    }

    // Standalone previews never load recovered files or query the monitor topology.
    internal static void RenderPreview(string path)
    {
        using var dialog = CreatePreviewWindow();
        dialog.RenderOfflinePreview(path);
    }

    internal static ChromeForm CreatePreview() => CreatePreviewWindow();

    private static RecoveryDialog CreatePreviewWindow()
    {
        static RecoveredGrid SampleGrid(int index, int columns, int rows, int count) => new()
        {
            Index = index, Columns = columns, Rows = rows,
            Icons = Enumerable.Range(0, count).Select(i => new GridIcon
            {
                Column = i < rows * 2 ? i / rows : columns - 1, Row = i % rows
            }).ToList()
        };
        var record = new GridRecord { Grids = [SampleGrid(0, 22, 13, 31), SampleGrid(1, 12, 19, 24)] };
        var dialog = new RecoveryDialog(null, [new RecoveredSource("示例网格.json", record, [])]);
        dialog.PrepareOfflinePreview();
        return dialog;
    }

    /// <summary>First (ordinal by file name) record in recovered-layouts that passes full validation, or null.</summary>
    public static string? FindFirstValidRecoveredPath(string rootPath) =>
        LoadValidRecords(rootPath, out _).FirstOrDefault()?.FilePath;

    // Offline validation entry point: no windows, desktop reads, or persistent writes.
    internal static void ValidateJson(byte[] bytes) => _ = ReadRecord(bytes);

    private sealed record RecoveredSource(string FilePath, GridRecord Record, byte[] Bytes);

    private static List<RecoveredSource> LoadValidRecords(string rootPath, out int rejected)
    {
        rejected = 0;
        var result = new List<RecoveredSource>();
        if (string.IsNullOrWhiteSpace(rootPath)) return result;
        string folder = Path.Combine(Path.GetFullPath(rootPath), "recovered-layouts");
        if (!Directory.Exists(folder)) return result;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json").Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                byte[] bytes;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length is < 2 or > MaxRecordBytes) throw new InvalidDataException("历史网格文件为空或超过 16 MB。");
                    bytes = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(bytes);
                }
                result.Add(new RecoveredSource(path, ReadRecord(bytes), bytes));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { rejected++; }
        }
        return result;
    }

    private static GridRecord ReadRecord(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 2 or > MaxRecordBytes) throw new InvalidDataException("历史网格文件为空或超过 16 MB。");
        GridRecord record;
        try
        {
            record = JsonSerializer.Deserialize<GridRecord>(bytes, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                MaxDepth = 32
            }) ?? throw new InvalidDataException("历史网格记录为空。");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("历史网格 JSON 无法解析。", exception);
        }
        Validate(record);
        return record;
    }

    private static void Validate(GridRecord record)
    {
        if (record.Kind != "historical-grid-candidate" || !record.NotYetAnAbsolutePixelSnapshot)
            throw new InvalidDataException("文件不是待核验的历史网格记录。");
        if (record.SourceSha256 is null || record.SourceSha256.Length != 64 || record.SourceSha256.Any(c => !Uri.IsHexDigit(c))
            || record.RecordIndex is < 0 or > 1000000 || record.RecordOffset < 0 || record.RecordEnd <= record.RecordOffset)
            throw new InvalidDataException("历史记录来源标识无效。");
        if (record.IconSize is < 0 or > 1024 || record.IconSize is > 0 and < 8)
            throw new InvalidDataException("历史记录的图标大小无效（必须为 0 表示未知，或 8–1024 像素）。");
        if (record.Grids is null || record.Grids.Count != 2)
            throw new InvalidDataException("此预览器需要一份包含两个独立网格的双屏记录。");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new HashSet<int>();
        foreach (var grid in record.Grids)
        {
            if (grid is null || grid.Index < 0 || !indexes.Add(grid.Index)
                || grid.Columns is < 1 or > 4096 || grid.Rows is < 1 or > 4096
                || grid.Icons is null || grid.Icons.Count > 20000)
                throw new InvalidDataException("历史网格尺寸或编号无效。");
            var cells = new HashSet<(double Column, double Row)>();
            foreach (var icon in grid.Icons)
            {
                if (icon is null || string.IsNullOrWhiteSpace(icon.Id) || icon.Id.Length > 32768 || icon.Id.Contains('\0')
                    || icon.Name is null || icon.Name.Length > 8192 || icon.Name.Contains('\0') || !ids.Add(icon.Id)
                    || !double.IsFinite(icon.Column) || !double.IsFinite(icon.Row)
                    || icon.Column < 0 || icon.Column >= grid.Columns || icon.Row < 0 || icon.Row >= grid.Rows
                    || !cells.Add((icon.Column, icon.Row)))
                    throw new InvalidDataException("历史记录包含无效坐标或重复的图标标识。");
            }
        }
        if (ids.Count is < 1 or > 20000) throw new InvalidDataException("历史记录中的图标数量无效。");
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private sealed class GridRecord
    {
        public string Kind { get; set; } = "";
        public string SourceSha256 { get; set; } = "";
        public int RecordIndex { get; set; }
        public int RecordOffset { get; set; }
        public int RecordEnd { get; set; }
        public int IconSize { get; set; }
        public bool NotYetAnAbsolutePixelSnapshot { get; set; }
        public JsonElement? UserConfirmation { get; set; }
        public List<RecoveredGrid> Grids { get; set; } = new();

        public bool UserConfirmed => UserConfirmation is { } value
            && TryGetProperty(value, "gridArrangementConfirmedByUser", out var confirmed) && confirmed.ValueKind == JsonValueKind.True;

        /// <summary>Human description of user-confirmed modes, read from the record instead of hard-coded resolutions.</summary>
        public string? ConfirmedModes()
        {
            if (UserConfirmation is not { } confirmation) return null;
            string? Mode(string name)
            {
                if (!TryGetProperty(confirmation, name, out var mode)
                    || !TryGetProperty(mode, "width", out var width) || !TryGetProperty(mode, "height", out var height)
                    || width.ValueKind != JsonValueKind.Number || height.ValueKind != JsonValueKind.Number
                    || !width.TryGetInt32(out int w) || !height.TryGetInt32(out int h) || w is < 1 or > 131072 || h is < 1 or > 131072)
                    return null;
                return $"{w} × {h}";
            }
            string? primary = Mode("primary"), secondary = Mode("secondary");
            if (primary is null && secondary is null) return null;
            return string.Join(" 与 ", new[] { primary is null ? null : primary + " 主屏", secondary is null ? null : secondary + " 副屏" }.Where(x => x != null));
        }
    }

    private sealed class RecoveredGrid
    {
        public int Index { get; set; }
        public int Columns { get; set; }
        public int Rows { get; set; }
        public uint NativeFlag { get; set; }
        public List<GridIcon> Icons { get; set; } = new();
    }

    private sealed class GridIcon
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double Column { get; set; }
        public double Row { get; set; }
    }

    private sealed record MonitorChoice(MonitorState Monitor, int Number)
    {
        public override string ToString() => $"屏幕 {Number}：{Monitor.Width} × {Monitor.Height}，{Monitor.Dpi * 100 / 96}%{(Monitor.Primary ? "，主屏" : "")}，位置 ({Monitor.X}, {Monitor.Y})";
    }

    private sealed record SourceChoice(RecoveredSource Source, int Number)
    {
        public override string ToString() => $"记录 {Number} · {Path.GetFileName(Source.FilePath)} · {Source.Record.Grids.Sum(g => g.Icons.Count)} 个图标";
    }

    private sealed class RecoveryDialog : ChromeForm
    {
        private readonly LayoutStore? store;
        private readonly IReadOnlyList<RecoveredSource> sources;
        private readonly List<DarkComboBox> mappings = new();
        private readonly List<Label> gridLabels = new();
        private readonly GridPreview[] previews = [new GridPreview(), new GridPreview()];
        private readonly Label title = UiTheme.MakeLabel("", UiTheme.Heading, UiTheme.Text);
        private readonly Label intro = UiTheme.MakeLabel("", UiTheme.Body, UiTheme.TextMuted, autoSize: false);
        private readonly Label connection = UiTheme.MakeLabel("", UiTheme.Body, UiTheme.Text, autoSize: false);
        private readonly TextBox explanation = new()
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface,
            ForeColor = UiTheme.TextMuted, Font = UiTheme.Small, ScrollBars = ScrollBars.None, TabStop = false
        };
        private readonly DarkComboBox sourcePicker = new() { Width = 360, Margin = Padding.Empty };
        private readonly VaultButton export = new("导出原始网格记录");
        private readonly VaultButton refresh = new("刷新当前屏幕");
        private readonly VaultButton generate = new("生成待确认布局");
        private readonly VaultButton collect = new("适配当前屏幕并收纳外屏", ButtonKind.Primary);
        private readonly VaultButton close = new("关闭", ButtonKind.Subtle);
        private RecoveredSource current;
        private List<MonitorState> monitors = new();

        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public RecoveryDialogResult? Outcome { get; private set; }

        public RecoveryDialog(LayoutStore? store, IReadOnlyList<RecoveredSource> sources)
            : base(resizable: true, minimize: true)
        {
            this.store = store;
            this.sources = sources;
            current = sources[0];
            SuspendLayout();
            ClientSize = new Size(1040, 786);
            MinimumSize = new Size(910, 648);
            StartPosition = FormStartPosition.CenterParent;
            BuildUi();
            ShowSource(current);
            RefreshMonitors();
            ResumeLayout(false);
            PerformLayout();
        }

        private void BuildUi()
        {
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 10, 20, 14), ColumnCount = 1, RowCount = 6, BackColor = UiTheme.Background, Margin = Padding.Empty };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 144));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 104));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, AutoSize = true, BackColor = UiTheme.Background, Margin = new Padding(0, 0, 0, 10) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            header.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            title.Anchor = AnchorStyles.Left;
            header.Controls.Add(title, 0, 0);
            intro.Dock = DockStyle.Fill;
            intro.Margin = new Padding(0, 4, 0, 0);
            header.Controls.Add(intro, 0, 1);
            header.SetColumnSpan(intro, 2);
            if (sources.Count > 1)
            {
                for (int index = 0; index < sources.Count; index++) sourcePicker.Items.Add(new SourceChoice(sources[index], index + 1));
                sourcePicker.SelectedIndex = 0;
                sourcePicker.SelectedIndexChanged += (_, _) =>
                {
                    if (sourcePicker.SelectedItem is SourceChoice choice && !ReferenceEquals(choice.Source, current))
                    {
                        ShowSource(choice.Source);
                        RefreshMonitors();
                    }
                };
                sourcePicker.Anchor = AnchorStyles.Right;
                header.Controls.Add(sourcePicker, 1, 0);
            }
            root.Controls.Add(header, 0, 0);

            var connectionCard = new RoundedPanel
            {
                Dock = DockStyle.Fill, Padding = new Padding(18, 6, 16, 6), Margin = new Padding(0, 0, 0, 12),
                BackColor = UiTheme.Blend(UiTheme.Card, UiTheme.Accent, 0.08F), BorderColor = UiTheme.Blend(UiTheme.Border, UiTheme.Accent, 0.35F),
                AccentStripe = UiTheme.Accent
            };
            connection.Dock = DockStyle.Fill;
            connection.TextAlign = ContentAlignment.MiddleLeft;
            connection.AutoEllipsis = true;
            connectionCard.Controls.Add(connection);
            root.Controls.Add(connectionCard, 0, 1);

            var previewRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = UiTheme.Background, Margin = new Padding(0, 0, 0, 12) };
            previewRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            previewRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            for (int index = 0; index < previews.Length; index++)
            {
                previews[index].Dock = DockStyle.Fill;
                previews[index].Margin = new Padding(index == 0 ? 0 : 7, 0, index == 0 ? 7 : 0, 0);
                previewRow.Controls.Add(previews[index], index, 0);
            }
            root.Controls.Add(previewRow, 0, 2);

            var assignCard = new RoundedPanel { Dock = DockStyle.Fill, Padding = new Padding(18, 10, 18, 10), Margin = new Padding(0, 0, 0, 12) };
            var assignments = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, BackColor = assignCard.BackColor, Margin = Padding.Empty };
            assignments.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            assignments.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            assignments.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            assignments.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            assignments.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            var assignTitle = UiTheme.MakeLabel("接回双屏后，请手动为每个网格选择对应的屏幕", UiTheme.SmallBold, UiTheme.Accent);
            assignments.Controls.Add(assignTitle, 0, 0);
            assignments.SetColumnSpan(assignTitle, 2);
            for (int index = 0; index < 2; index++)
            {
                var label = UiTheme.MakeLabel("", UiTheme.Body, UiTheme.Text);
                label.Anchor = AnchorStyles.Left;
                label.Margin = new Padding(0, 0, 28, 0);
                gridLabels.Add(label);
                assignments.Controls.Add(label, 0, index + 1);
                var combo = new DarkComboBox { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4) };
                combo.SelectedIndexChanged += (_, _) => UpdateAvailability();
                mappings.Add(combo);
                assignments.Controls.Add(combo, 1, index + 1);
            }
            assignCard.Controls.Add(assignments);
            root.Controls.Add(assignCard, 0, 3);

            var explanationCard = new RoundedPanel { Dock = DockStyle.Fill, BackColor = UiTheme.Surface, Padding = new Padding(14, 10, 8, 8), Radius = 10, Margin = new Padding(0, 0, 0, 12) };
            explanationCard.Controls.Add(explanation);
            UiTheme.UseDarkScrollbars(explanation);
            UiTheme.AutoScrollBars(explanation);
            root.Controls.Add(explanationCard, 0, 4);

            var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6, RowCount = 1, AutoSize = true, BackColor = UiTheme.Background, Margin = Padding.Empty };
            for (int i = 0; i < 6; i++)
                actions.ColumnStyles.Add(i == 2 ? new ColumnStyle(SizeType.Percent, 100) : new ColumnStyle(SizeType.AutoSize));
            export.Click += (_, _) => Perform(ExportRaw);
            refresh.Click += (_, _) => Perform(_ => RefreshMonitors());
            generate.Click += (_, _) => Perform(GenerateCandidate);
            collect.Click += (_, _) => Perform(store =>
            {
                var result = CollectionDialog.ShowDialog(this, store, CollectionProjection.FromRecovered(current.FilePath));
                if (result is null) return;
                var saved = result.SavedLayoutId is { } id ? store.LoadAll().FirstOrDefault(layout => layout.Id == id) : null;
                if (saved != null) Outcome = new RecoveryDialogResult(saved, FromCollection: true);
                DialogResult = DialogResult.OK;
                Close();
            });
            close.Click += (_, _) => Close();
            close.Margin = Padding.Empty;
            actions.Controls.Add(export, 0, 0);
            actions.Controls.Add(refresh, 1, 0);
            actions.Controls.Add(generate, 3, 0);
            actions.Controls.Add(collect, 4, 0);
            actions.Controls.Add(close, 5, 0);
            root.Controls.Add(actions, 0, 5);
            CancelButton = close;
        }

        private void ShowSource(RecoveredSource source)
        {
            current = source;
            var record = source.Record;
            Text = record.UserConfirmed ? "双屏历史记录 · 网格已确认" : "双屏历史记录 · 待核验";
            title.Text = $"找到了两个网格，共 {record.Grids.Sum(g => g.Icons.Count)} 个图标";
            intro.Text = record.UserConfirmed
                ? $"网格摆放已由你确认。下图展示各屏内的位置，可通过“{collect.Text}”按当前连接情况处理。记录日期和历史绝对像素坐标仍未确定。"
                : "记录日期未知，无法确认这就是断开双屏前的最后摆放。下图展示各屏内的网格位置；当年的屏幕左右顺序、主屏和绝对像素位置尚未确认。";
            int tallest = record.Grids.Max(g => g.Rows);
            for (int index = 0; index < previews.Length; index++)
            {
                var grid = record.Grids[index];
                // Purely visual: the taller grid is tinted teal. No primary/secondary claim is derived from it.
                previews[index].SetGrid(grid.Index, grid.Columns, grid.Rows,
                    grid.Icons.Select(icon => (icon.Column, icon.Row)).ToArray(), grid.Rows == tallest && record.Grids.Count(g => g.Rows == tallest) == 1);
                gridLabels[index].Text = $"网格 {(long)grid.Index + 1} · {grid.Columns}×{grid.Rows} · {grid.Icons.Count} 个图标";
            }
        }

        private void RefreshMonitors()
        {
            monitors = store != null ? NativeDesktop.GetMonitors() : [new MonitorState("DEMO", 0, 0, 2560, 1440, true)];
            foreach (var combo in mappings)
            {
                combo.BeginUpdate();
                combo.Items.Clear();
                combo.Items.Add("请选择此网格对应的当前屏幕");
                for (int i = 0; i < monitors.Count; i++) combo.Items.Add(new MonitorChoice(monitors[i], i + 1));
                combo.SelectedIndex = 0;
                combo.Enabled = monitors.Count >= current.Record.Grids.Count;
                combo.EndUpdate();
            }
            UpdateAvailability();
        }

        private void UpdateAvailability()
        {
            var record = current.Record;
            bool enough = monitors.Count >= record.Grids.Count;
            bool selected = mappings.All(combo => combo.SelectedItem is MonitorChoice);
            bool unique = selected && mappings.Select(combo => ((MonitorChoice)combo.SelectedItem!).Monitor).Distinct().Count() == record.Grids.Count;
            generate.Enabled = enough && unique;
            string modes = record.ConfirmedModes() is { } confirmed ? $"（已确认：{confirmed}）" : "";
            connection.Text = enough
                ? $"当前连接 {monitors.Count} 屏。请选择两份网格分别属于哪块屏幕；生成时还会检查网格尺寸与每屏的实际图标基准。"
                : $"当前只连接 {monitors.Count} 屏，可以预览、导出或直接“{collect.Text}”。生成像素候选需要接回原来的双屏{modes}。";
            explanation.Text = (record.UserConfirmed
                    ? "这份网格摆放已由你确认；记录日期、历史绝对像素原点和历史图标大小仍未确定。\r\n"
                    : "这份缓存只证明曾保存过上述两份网格；没有保存可确认的日期与当时屏幕原点，历史图标大小也未知。\r\n")
                + (enough
                    ? unique
                        ? "生成不会移动图标。仅在当前工作区的行列数完全匹配，且每块目标屏幕至少有两个不同位置、基准一致的现有图标可校准网格时，才保存待确认候选。"
                        : "请为两个网格各选一块不同的当前屏幕。映射不会自动猜测。"
                    : "当前屏幕数量不足，不生成像素布局，避免把历史双屏图标错误地挤到一块屏幕。原始网格可以单独导出备份。")
                + (store is null
                    ? "\r\n本图使用模拟网格与屏幕，未读取实际历史记录。"
                    : $"\r\n来源：Windows 缓存第 {record.RecordIndex + 1} 条记录，偏移 {record.RecordOffset}–{record.RecordEnd}；SHA-256 {record.SourceSha256[..16]}…；文件 {Path.GetFileName(current.FilePath)}");
        }

        private void GenerateCandidate(LayoutStore store)
        {
            if (!generate.Enabled) throw new InvalidOperationException("请先接回双屏，为两个网格各选一块不同的屏幕。");
            var record = current.Record;
            var choices = mappings.Select(combo => (MonitorChoice)combo.SelectedItem!).ToList();
            var before = NativeDesktop.Capture();
            if (!NativeDesktop.TopologyMatches(monitors, before.Monitors))
                throw new InvalidOperationException("屏幕配置刚发生变化，请点击“刷新当前屏幕”后重新选择。");
            var currentIds = before.Icons.Select(icon => icon.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int missing = record.Grids.Sum(grid => grid.Icons.Count(icon => !currentIds.Contains(icon.Id)));
            if (missing > 0)
                throw new InvalidOperationException($"有 {missing} 个历史图标在当前桌面找不到相同标识，已取消生成。请先核对被删除、移动或重命名的项目；原始历史网格仍可预览和导出，没有丢弃任何历史图标。");
            if (record.IconSize > 0 && record.IconSize != before.IconSize)
                throw new InvalidOperationException($"历史记录的图标大小为 {record.IconSize}px，当前为 {before.IconSize}px。请先调整为相同大小，再生成候选。");
            if (before.Monitors.Any(m => m.Dpi != 96))
                throw new InvalidOperationException("历史网格的 DPI 无法独立确认。此转换目前只支持全部屏幕为 100%（96 DPI）的组合；其他缩放请保留原始网格，暂不生成像素候选。");
            var spacing = NativeDesktop.GetGridSpacing();
            if (spacing.X is < 8 or > 4096 || spacing.Y is < 8 or > 4096)
                throw new InvalidOperationException("无法取得可验证的当前图标网格间距。");
            var icons = new List<DesktopIcon>();
            var occupied = new HashSet<(int X, int Y)>();
            var mappingsDescription = new List<string>();
            for (int index = 0; index < record.Grids.Count; index++)
            {
                var grid = record.Grids[index];
                var chosen = choices[index].Monitor;
                // Use the freshly captured monitor so its work area reflects the current taskbar.
                var monitor = before.Monitors.FirstOrDefault(m => m.X == chosen.X && m.Y == chosen.Y && m.Width == chosen.Width && m.Height == chosen.Height)
                    ?? throw new InvalidOperationException("无法核验某块屏幕的工作区，请刷新当前屏幕。");
                var work = monitor.GetEffectiveWorkArea();
                int columns = work.Width / spacing.X;
                int rows = work.Height / spacing.Y;
                if (columns != grid.Columns || rows != grid.Rows)
                    throw new InvalidOperationException($"网格 {grid.Index + 1} 为 {grid.Columns} 列 × {grid.Rows} 行，但所选屏幕当前工作区为 {columns} 列 × {rows} 行。请核对对应屏幕、分辨率、任务栏与图标大小；没有生成候选。");
                var samples = before.Icons.Where(icon => work.Contains(icon.X, icon.Y)).DistinctBy(icon => (icon.X, icon.Y)).ToList();
                var groups = samples.GroupBy(icon => (X: Mod(icon.X - work.X, spacing.X), Y: Mod(icon.Y - work.Y, spacing.Y)))
                    .OrderByDescending(group => group.Count()).ToList();
                // Strict majority, same rule as CollectionProjection: exactly half is not a reliable phase.
                if (groups.Count == 0 || groups[0].Count() < 2 || groups[0].Count() * 2 <= samples.Count
                    || (groups.Count > 1 && groups[0].Count() == groups[1].Count()))
                    throw new InvalidOperationException($"所选屏幕 {choices[index].Number} 缺少至少两个基准一致、位置不同的现有图标，无法安全校准。请先保存当前布局，再自行把至少两个图标放到该屏的网格上，然后重试；程序不会替你移动图标。");
                var anchor = groups[0].Key;
                foreach (var icon in grid.Icons)
                {
                    double exactX = work.X + anchor.X + icon.Column * spacing.X;
                    double exactY = work.Y + anchor.Y + icon.Row * spacing.Y;
                    int x = checked((int)Math.Round(exactX));
                    int y = checked((int)Math.Round(exactY));
                    if (Math.Abs(exactX - x) > 0.001 || Math.Abs(exactY - y) > 0.001 || !work.Contains(x, y)
                        || (long)x + before.IconSize > (long)work.Right || (long)y + before.IconSize > (long)work.Bottom
                        || !occupied.Add((x, y)))
                        throw new InvalidOperationException($"网格 {grid.Index + 1} 有位置无法精确映射到当前工作区，已取消生成。");
                    icons.Add(new DesktopIcon(icon.Id, icon.Name, x, y));
                }
                mappingsDescription.Add($"网格{grid.Index + 1}→当前屏幕{choices[index].Number}({monitor.Width}×{monitor.Height}，原点{monitor.X},{monitor.Y}，工作区基准{anchor.X},{anchor.Y})");
            }
            if (!NativeDesktop.TopologyMatches(before.Monitors, NativeDesktop.GetMonitors()))
                throw new InvalidOperationException("屏幕配置正在变化，已取消生成，请稍后刷新。");
            // Both saves are independent; not a single desktop icon is moved here.
            store.Save("历史转换前 · " + DateTime.Now.ToString("MM-dd HH:mm:ss"), before, "before-restore");
            // The candidate is grid-derived: keep the snap flag so later spacing changes can still be adapted by column/row.
            var candidate = before with { Icons = icons, FolderFlags = before.FolderFlags | 0x4u };
            string notes = $"历史网格候选：Windows 缓存第 {record.RecordIndex + 1} 条，偏移 {record.RecordOffset}–{record.RecordEnd}，源 SHA-256 {record.SourceSha256}。\n"
                + "记录日期、历史屏幕绝对原点与历史图标大小未知，不能确认是断开双屏前的最后摆放。以下像素位置由用户指定当前屏幕映射，并按当前每屏图标基准重建，尚待用户核验。\n"
                + string.Join("；", mappingsDescription) + $"；当前间距{spacing.X}×{spacing.Y}，当前图标大小{before.IconSize}px。生成过程没有移动图标。";
            var saved = store.Save("待确认 · 找回的双屏网格 · " + DateTime.Now.ToString("MM-dd HH:mm"), candidate, "historical-candidate", notes);
            Outcome = new RecoveryDialogResult(saved, FromCollection: false);
            VaultDialog.Show(this, "已保存待确认布局，尚未恢复桌面图标。\n\n请在主窗口检查候选预览和来源说明，再决定是否手动恢复。转换前的当前桌面也已备份。", "候选已生成", DialogKind.Success);
            DialogResult = DialogResult.OK;
            Close();
        }

        private void ExportRaw(LayoutStore store)
        {
            using var dialog = new SaveFileDialog { Filter = "历史网格记录 (*.json)|*.json", FileName = "待核验的双屏网格记录.json" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string destination = Path.GetFullPath(dialog.FileName);
            string relative = Path.GetRelativePath(store.RootPath, destination);
            if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative))
                throw new InvalidOperationException("请选择数据目录以外的位置导出，避免覆盖原始记录和已有布局。");
            LayoutStore.AtomicWriteBytes(destination, current.Bytes);
            VaultDialog.Show(this, "原始网格记录已导出。它包含图标名称与路径，请保存到自己的备份位置。", "导出完成", DialogKind.Success);
        }

        internal void RenderOfflinePreview(string path)
        {
            try
            {
                Show();
                SavePreviewPng(path);
                File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
                {
                    Success = true, CornerRadius, Rounded = Region != null, RealWindowsTouched = false,
                    Monitors = monitors.Count,
                    Records = sources.Count,
                    Grids = current.Record.Grids.Select(g => new { g.Index, g.Columns, g.Rows, Icons = g.Icons.Count }),
                    ConversionEnabled = generate.Enabled,
                    Connection = connection.Text,
                    Explanation = explanation.Text,
                    Theme = "dark",
                    DeviceDpi,
                    UiTheme.PreviewScale, Width, Height, SyntheticDesktop = true,
                    DesktopModified = false
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception exception)
            {
                Environment.ExitCode = 1;
                try { File.WriteAllText(path + ".error.txt", exception.ToString()); } catch { /* Diagnostics only. */ }
            }
            finally { Close(); }
        }

        private void Perform(Action<LayoutStore> action)
        {
            if (store is null) return;
            try { action(store); }
            catch (Exception exception)
            {
                store.AppendActivityLog("双屏历史记录操作未完成：" + exception);
                VaultDialog.Show(this, exception.Message, "操作未完成", DialogKind.Warning);
            }
        }

        private static int Mod(int value, int spacing) => (value % spacing + spacing) % spacing;
    }

    /// <summary>Dark blueprint grid: faint cell lines, rounded frame and glowing icon cells.</summary>
    private sealed class GridPreview : Control
    {
        private int index;
        private int columns = 1;
        private int rows = 1;
        private (double Column, double Row)[] cells = [];
        private bool tall;

        public GridPreview()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = UiTheme.Canvas;
        }

        public void SetGrid(int gridIndex, int gridColumns, int gridRows, (double Column, double Row)[] gridCells, bool emphasize)
        {
            index = gridIndex;
            columns = Math.Max(1, gridColumns);
            rows = Math.Max(1, gridRows);
            cells = gridCells;
            tall = emphasize;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            int Px(int value) => UiTheme.ScaleLogical(this, value);
            var graphics = e.Graphics;
            graphics.Clear(Parent?.BackColor ?? UiTheme.Background);
            if (Width < Px(48) || Height < Px(48)) return;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color edge = tall ? UiTheme.Accent : UiTheme.Violet;
            var frame = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
            using (var path = UiTheme.RoundedRect(frame, Px(12)))
            {
                using (var fill = new SolidBrush(UiTheme.Canvas)) graphics.FillPath(fill, path);
                using var pen = new Pen(UiTheme.Blend(UiTheme.Border, edge, 0.28F));
                graphics.DrawPath(pen, path);
            }
            int headerHeight = Px(46), inset = Px(14);
            var header = new Rectangle(inset, 0, Width - 2 * inset, headerHeight);
            string name = $"网格 {(long)index + 1}";
            const TextFormatFlags format = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
            var fonts = UiTheme.For(this);
            int nameWidth = Math.Min(header.Width / 2, TextRenderer.MeasureText(graphics, name, fonts.BodyBold).Width + Px(6));
            TextRenderer.DrawText(graphics, name, fonts.BodyBold, header with { Width = nameWidth }, edge, format);
            var detail = new Rectangle(header.Left + nameWidth, header.Top, header.Width - nameWidth, header.Height);
            TextRenderer.DrawText(graphics, $"{columns} 列 × {rows} 行 · {cells.Length} 个图标", fonts.Small, detail, UiTheme.TextMuted,
                TextFormatFlags.Right | format);

            float pad = Px(18);
            float step = Math.Min((Width - pad * 2) / columns, (Height - headerHeight - pad) / rows);
            if (step <= 0) return;
            float left = (Width - step * columns) / 2F;
            float top = headerHeight + (Height - headerHeight - pad - step * rows) / 2F;
            var board = new RectangleF(left, top, step * columns, step * rows);
            using (var boardPath = UiTheme.RoundedRect(RectangleF.Inflate(board, Px(3), Px(3)), Px(6)))
            {
                using var fill = new SolidBrush(UiTheme.Blend(UiTheme.Canvas, edge, 0.05F));
                graphics.FillPath(fill, boardPath);
                using var glow = new Pen(Color.FromArgb(42, edge), Px(4));
                graphics.DrawPath(glow, boardPath);
                using var border = new Pen(edge, Px(1));
                graphics.DrawPath(border, boardPath);
            }
            if (step >= Px(4))
            {
                using var lines = new Pen(Color.FromArgb(36, edge));
                for (int column = 1; column < columns; column++)
                    graphics.DrawLine(lines, left + column * step, top, left + column * step, top + rows * step);
                for (int row = 1; row < rows; row++)
                    graphics.DrawLine(lines, left, top + row * step, left + columns * step, top + row * step);
            }
            float size = Math.Clamp(step * 0.56F, 1F, Px(10));
            float glowSize = Math.Min(Px(2), step * 0.14F);
            using var dot = new SolidBrush(edge);
            using var halo = new SolidBrush(Color.FromArgb(55, edge));
            foreach (var (column, row) in cells)
            {
                float x = left + ((float)column + 0.5F) * step - size / 2F;
                float y = top + ((float)row + 0.5F) * step - size / 2F;
                if (glowSize >= 1F) graphics.FillRectangle(halo, x - glowSize, y - glowSize, size + 2 * glowSize, size + 2 * glowSize);
                graphics.FillRectangle(dot, x, y, size, size);
            }
        }
    }
}
