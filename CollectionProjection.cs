using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace DesktopLayoutVault;

/// <summary>X/Y are local pixels for normal presets, or column/row for recovered grids.</summary>
public sealed record CollectionIcon(string Id, string Name, double X, double Y);

public sealed record CollectionScreen(string Key, string Label, int Width, int Height, int Dpi,
    bool Primary, List<CollectionIcon> Icons, bool IsGrid, int Columns = 0, int Rows = 0)
{
    public int SourceSpacingX { get; init; }
    public int SourceSpacingY { get; init; }
    public int SourceAnchorX { get; init; }
    public int SourceAnchorY { get; init; }
    public bool HasSourceGrid { get; init; }
    public bool SourceSnapToGrid { get; init; }
    public int SourceWorkOffsetX { get; init; }
    public int SourceWorkOffsetY { get; init; }
    public bool HasSourceWorkArea { get; init; }
}

/// <summary>IconSize zero means the recovered source did not establish its historical pixel size.</summary>
public sealed record CollectionPreset(string Name, int IconSize, List<CollectionScreen> Screens, string? Notes = null)
{
    /// <summary>Unprojected source retained for the operation backup, never duplicated into normalized JSON.</summary>
    [JsonIgnore]
    public string? OriginalJson { get; init; }
}

/// <summary>OffscreenIcons carry identities only; their X/Y are deliberately zero, never target pixels.</summary>
public sealed record CollectionProjectionResult(List<DesktopIcon> VisibleTargets, List<DesktopIcon> OffscreenIcons,
    List<string> Warnings);

/// <summary>Pure source loading and projection. Never reads the live desktop or moves files/icons.</summary>
public static class CollectionProjection
{
    private const int MaxIcons = 20000;
    private const int MaxSourceBytes = 16 * 1024 * 1024;

    public static CollectionPreset FromSaved(SavedLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var snapshot = layout.Snapshot ?? throw Bad("预设缺少图标布局。");
        ValidateCurrentShape(snapshot);
        if (snapshot.Monitors.Count(m => m.Primary) != 1) throw Bad("预设必须包含一块主屏。");
        if (snapshot.IconSize is < 8 or > 1024) throw Bad("预设的图标大小无效。");
        var screens = snapshot.Monitors.Select((monitor, index) => new CollectionScreen(
            "saved-screen-" + index,
            $"屏幕 {index + 1}{(monitor.Primary ? " · 主屏" : "")} · {monitor.Width} × {monitor.Height}",
            monitor.Width, monitor.Height, monitor.Dpi, monitor.Primary, new List<CollectionIcon>(), false)
        {
            SourceWorkOffsetX = monitor.HasWorkArea ? monitor.WorkX - monitor.X : 0,
            SourceWorkOffsetY = monitor.HasWorkArea ? monitor.WorkY - monitor.Y : 0,
            HasSourceWorkArea = monitor.HasWorkArea
        }).ToList();
        foreach (var icon in snapshot.Icons)
        {
            var ownerMonitor = NativeDesktop.FindOwnerMonitor(icon.X, icon.Y, snapshot.Monitors, snapshot.IconSize);
            if (ownerMonitor is null)
                throw Bad("预设中有图标不在唯一的保存屏幕内，无法判断其所属屏幕。请重新保存这份布局。");
            int ownerIndex = snapshot.Monitors.IndexOf(ownerMonitor);
            double localX = Math.Clamp((double)icon.X - ownerMonitor.X, 0d, ownerMonitor.Width - 1);
            double localY = Math.Clamp((double)icon.Y - ownerMonitor.Y, 0d, ownerMonitor.Height - 1);
            screens[ownerIndex].Icons.Add(new CollectionIcon(icon.Id, icon.Name, localX, localY));
        }
        var declaredSpacing = SourceSpacing(snapshot, layout.Notes);
        for (int index = 0; index < screens.Count; index++)
            screens[index] = AttachSourceGrid(screens[index], declaredSpacing,
                (snapshot.FolderFlags & 0x4) != 0);
        var preset = new CollectionPreset(layout.Name, snapshot.IconSize, screens, layout.Notes)
        {
            OriginalJson = JsonSerializer.Serialize(layout, new JsonSerializerOptions
            {
                WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            })
        };
        ValidatePreset(preset);
        return preset;
    }

    public static CollectionPreset FromRecovered(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 2 or > MaxSourceBytes) throw Bad("历史网格文件为空或超过 16 MB。");
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string originalJson = reader.ReadToEnd();
        RecoveredRecord record;
        try
        {
            record = JsonSerializer.Deserialize<RecoveredRecord>(originalJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true, MaxDepth = 32
            }) ?? throw Bad("历史网格记录为空。");
        }
        catch (JsonException e) { throw new InvalidDataException("历史网格 JSON 无法解析。", e); }
        if (record.Kind != "historical-grid-candidate" || !record.NotYetAnAbsolutePixelSnapshot
            || record.SourceSha256 is null || record.SourceSha256.Length != 64
            || record.SourceSha256.Any(c => !Uri.IsHexDigit(c)) || record.RecordIndex < 0
            || record.RecordOffset < 0 || record.RecordEnd <= record.RecordOffset
            || record.Grids is null || record.Grids.Count is < 1 or > 16)
            throw Bad("历史网格记录的来源或结构无效。");

        var confirmation = record.UserConfirmation;
        bool confirmed = confirmation?.GridArrangementConfirmedByUser == true;
        int confirmedPrimaryGridIndex = -1;
        bool knownConfirmedPair = confirmed
            && confirmation?.Primary is { } confirmedPrimary
            && confirmation.Secondary is { } confirmedSecondary
            && TryMatchConfirmedPair(record.Grids, confirmedPrimary, confirmedSecondary, out confirmedPrimaryGridIndex);

        var keys = new HashSet<int>();
        var screens = new List<CollectionScreen>();
        foreach (var grid in record.Grids)
        {
            if (grid is null || grid.Index < 0 || !keys.Add(grid.Index)
                || grid.Columns is < 1 or > 4096 || grid.Rows is < 1 or > 4096 || grid.Icons is null)
                throw Bad("历史网格的编号、尺寸或图标列表无效。");
            bool isPrimary = knownConfirmedPair && grid.Index == confirmedPrimaryGridIndex;
            int width = knownConfirmedPair ? (isPrimary ? confirmation!.Primary!.Width : confirmation!.Secondary!.Width) : 0;
            int height = knownConfirmedPair ? (isPrimary ? confirmation!.Primary!.Height : confirmation!.Secondary!.Height) : 0;
            var cells = new HashSet<(double X, double Y)>();
            var icons = new List<CollectionIcon>();
            foreach (var icon in grid.Icons)
            {
                if (icon is null || !double.IsFinite(icon.Column) || !double.IsFinite(icon.Row)
                    || icon.Column < 0 || icon.Column >= grid.Columns || icon.Row < 0 || icon.Row >= grid.Rows
                    || !cells.Add((icon.Column, icon.Row))) throw Bad("历史网格中有重复位置或越界坐标。");
                icons.Add(new CollectionIcon(icon.Id, icon.Name, icon.Column, icon.Row));
            }
            string label = $"网格 {grid.Index + 1} · {grid.Columns}列 × {grid.Rows}行 · {icons.Count}个图标";
            if (knownConfirmedPair) label += isPrimary ? $" · 已确认主屏 {width}×{height}" : $" · 已确认副屏 {width}×{height}";
            screens.Add(new CollectionScreen("grid-" + grid.Index, label, width, height, 0,
                isPrimary, icons, true, grid.Columns, grid.Rows));
        }
        if (record.IconSize is < 0 or > 1024 || record.IconSize is > 0 and < 8)
            throw Bad("历史记录的图标大小无效。");
        string notes = (confirmed ? "网格摆放已由用户确认。" : "历史网格摆放尚未由用户确认。")
            + "历史绝对屏幕原点、缩放和记录时间未确定；可见屏幕按当前实际网格校准，未映射屏幕仅按图标身份收纳。"
            + (knownConfirmedPair
                ? $"已确认 {confirmation!.Primary!.Width}×{confirmation.Primary.Height} 主屏、{confirmation.Secondary!.Width}×{confirmation.Secondary.Height} 副屏；未据此推定水平偏移。"
                : "物理分辨率未确认，请按行列数手动选择对应的当前屏幕。");
        var preset = new CollectionPreset("找回的双屏图标布局", record.IconSize, screens, notes)
        {
            OriginalJson = originalJson
        };
        ValidatePreset(preset);
        return preset;
    }

    public static Dictionary<string, string?> SuggestMappings(CollectionPreset preset, IReadOnlyList<MonitorState> current)
    {
        ValidatePreset(preset);
        ValidateMonitors(current);
        var result = preset.Screens.ToDictionary(s => s.Key, _ => (string?)null, StringComparer.Ordinal);
        var assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in preset.Screens.OrderByDescending(s => s.Primary))
        {
            // Unknown recovered modes require a deliberate user choice and later grid calibration.
            if (source.Width == 0 || source.Height == 0) continue;
            var candidates = current.Where(m => !assigned.Contains(m.Device) && ModesMatch(source, m)).ToArray();
            var preferredPrimary = source.Primary ? candidates.Where(m => m.Primary).ToArray() : Array.Empty<MonitorState>();
            var choice = preferredPrimary.Length == 1 ? preferredPrimary[0] : candidates.Length == 1 ? candidates[0] : null;
            if (choice is null) continue;
            result[source.Key] = choice.Device;
            assigned.Add(choice.Device);
        }
        return result;
    }

    public static CollectionProjectionResult Project(CollectionPreset preset,
        IReadOnlyDictionary<string, MonitorState?> mapping, DesktopSnapshot current, (int X, int Y) spacing)
    {
        ArgumentNullException.ThrowIfNull(current);
        ValidateMonitors(current.Monitors);
        var workAreas = current.Monitors.ToDictionary(
            m => m.Device, m => m.GetEffectiveWorkArea(), StringComparer.OrdinalIgnoreCase);
        return Project(preset, mapping, current, spacing, workAreas);
    }

    public static CollectionProjectionResult Project(CollectionPreset preset,
        IReadOnlyDictionary<string, MonitorState?> mapping, DesktopSnapshot current, (int X, int Y) spacing,
        IReadOnlyDictionary<string, Rectangle> workAreas)
    {
        ValidatePreset(preset);
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(workAreas);
        ValidateCurrentShape(current);
        if (preset.IconSize > 0 && preset.IconSize != current.IconSize)
            throw Bad($"当前图标大小为 {current.IconSize}px，预设保存时为 {preset.IconSize}px，请先调整一致再应用。");
        int effectiveIconSize = preset.IconSize > 0 ? preset.IconSize : current.IconSize;
        var keys = preset.Screens.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        if (mapping.Keys.Any(key => !keys.Contains(key))) throw Bad("屏幕映射包含不属于此预设的屏幕。");
        var selectedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = new List<DesktopIcon>();
        var offscreen = new List<DesktopIcon>();
        var warnings = new List<string>();
        var occupied = new HashSet<(int X, int Y)>();
        foreach (var source in preset.Screens)
        {
            mapping.TryGetValue(source.Key, out var selected);
            if (selected is null)
            {
                // Ownership only: these coordinates are not physical pixels and must never be restored.
                offscreen.AddRange(source.Icons.Select(i => new DesktopIcon(i.Id, i.Name, 0, 0)));
                continue;
            }
            var actual = current.Monitors.SingleOrDefault(m => string.Equals(m.Device, selected.Device, StringComparison.OrdinalIgnoreCase));
            if (actual is null || actual != selected) throw Bad("所选屏幕的配置已变化，请刷新屏幕后重新选择。");
            if (!selectedDevices.Add(actual.Device)) throw Bad("同一块当前屏幕不能同时对应两块预设屏幕。");
            if (!ModesMatch(source, actual))
                throw Bad($"{source.Label} 与所选当前屏幕的分辨率或缩放不一致，请更换对应关系或先调整显示设置。");
            if (source.IsGrid)
            {
                if (actual.Dpi != 96) throw Bad("历史网格的缩放未知，当前转换只支持目标屏幕为 100%（96 DPI）。普通像素预设仍可使用已保存的其他缩放。");
                if (spacing.X is < 8 or > 4096 || spacing.Y is < 8 or > 4096)
                    throw Bad("当前桌面图标网格间距无效。");
                var work = GetWorkArea(workAreas, actual);
                if (work.Width / spacing.X != source.Columns || work.Height / spacing.Y != source.Rows)
                    throw Bad($"{source.Label} 与所选屏幕当前工作区的网格行列数不一致，请核对分辨率、任务栏及图标大小。");
                var samples = current.Icons.Where(i => work.Contains(i.X, i.Y)).DistinctBy(i => (i.X, i.Y)).ToArray();
                var groups = samples.GroupBy(i => (X: Mod(i.X - work.X, spacing.X), Y: Mod(i.Y - work.Y, spacing.Y)))
                    .OrderByDescending(group => group.Count()).ToArray();
                if (groups.Length == 0 || groups[0].Count() < 2 || groups[0].Count() * 2 <= samples.Length
                    || (groups.Length > 1 && groups[0].Count() == groups[1].Count()))
                    throw Bad("所选屏幕缺少至少两个基准一致、位置不同的现有图标，无法安全校准历史网格。请先保存当前布局并核对网格后重试。");
                var anchor = groups[0].Key;
                foreach (var icon in source.Icons)
                {
                    int x = Exact((double)work.X + anchor.X + icon.X * spacing.X);
                    int y = Exact((double)work.Y + anchor.Y + icon.Y * spacing.Y);
                    if (!work.Contains(x, y)
                        || (long)x + effectiveIconSize > (long)work.Right
                        || (long)y + effectiveIconSize > (long)work.Bottom)
                        throw Bad("历史网格坐标换算后超出所选屏幕工作区，已停止生成计划。");
                    AddTarget(visible, occupied, icon, x, y);
                }
            }
            else
            {
                // Windows will round off-grid targets when alignment is enabled. Preserve the
                // original column/row pattern only when source grid provenance is established.
                if ((current.FolderFlags & 0x4) != 0 && source.Icons.Count > 0)
                {
                    if (spacing.X is < 8 or > 4096 || spacing.Y is < 8 or > 4096)
                        throw Bad("当前已启用“与网格对齐”，但图标网格间距无效，无法精确应用此预设。");
                    var work = GetWorkArea(workAreas, actual);
                    var anchor = ResolvePixelAnchor(current, actual, work, spacing, workAreas, source, warnings);
                    bool rawAligned = source.Icons.All(icon =>
                    {
                        int x = Exact((double)actual.X + icon.X), y = Exact((double)actual.Y + icon.Y);
                        return work.Contains(x, y)
                            && (long)x + effectiveIconSize <= (long)work.Right
                            && (long)y + effectiveIconSize <= (long)work.Bottom
                            && Mod(x - work.X - anchor.X, spacing.X) == 0
                            && Mod(y - work.Y - anchor.Y, spacing.Y) == 0;
                    });
                    bool sourceGridUsable = source.SourceSnapToGrid && source.HasSourceGrid;
                    bool changedSpacing = source.SourceSpacingX != spacing.X || source.SourceSpacingY != spacing.Y;
                    if (sourceGridUsable && (changedSpacing || !rawAligned))
                    {
                        // Compute logical columns/rows relative to the work area origin so left/top taskbars
                        // cannot wrap modulo phases across spacing boundaries.
                        int workOffsetX = work.X - actual.X;
                        int workOffsetY = work.Y - actual.Y;
                        int firstSourceX = source.HasSourceWorkArea
                            ? source.SourceWorkOffsetX + source.SourceAnchorX
                            : workOffsetX + Mod(source.SourceAnchorX - workOffsetX, source.SourceSpacingX);
                        int firstSourceY = source.HasSourceWorkArea
                            ? source.SourceWorkOffsetY + source.SourceAnchorY
                            : workOffsetY + Mod(source.SourceAnchorY - workOffsetY, source.SourceSpacingY);
                        int maxColumns = work.Width / spacing.X;
                        int maxRows = work.Height / spacing.Y;
                        foreach (var icon in source.Icons)
                        {
                            int column = Exact((icon.X - firstSourceX) / source.SourceSpacingX);
                            int row = Exact((icon.Y - firstSourceY) / source.SourceSpacingY);
                            if (column < 0 || column >= maxColumns || row < 0 || row >= maxRows)
                                throw Bad("预设按原列/行适配后超出当前工作区，已停止生成计划；请核对任务栏和显示设置。");
                            int x = Exact((double)work.X + anchor.X + (double)column * spacing.X);
                            int y = Exact((double)work.Y + anchor.Y + (double)row * spacing.Y);
                            if (!work.Contains(x, y)
                                || (long)x + effectiveIconSize > (long)work.Right
                                || (long)y + effectiveIconSize > (long)work.Bottom)
                                throw Bad("预设按原列/行适配后超出当前工作区，已停止生成计划；请核对任务栏和显示设置。");
                            AddTarget(visible, occupied, icon, x, y);
                        }
                        warnings.Add($"预设网格{source.SourceSpacingX}×{source.SourceSpacingY}，当前{spacing.X}×{spacing.Y}；已按原列/行位置适配当前网格。");
                        continue;
                    }
                    if (!rawAligned)
                        throw Bad("预设像素坐标与当前“与网格对齐”设置不兼容，且无法可靠确认原始网格。请关闭桌面“与网格对齐”后再按原像素恢复，或使用已记录网格的预设。");
                }
                foreach (var icon in source.Icons)
                {
                    int x = Exact((double)actual.X + icon.X);
                    int y = Exact((double)actual.Y + icon.Y);
                    if (!Contains(actual, x, y)) throw Bad("预设图标换算后位于所选屏幕之外，已停止生成计划。");
                    AddTarget(visible, occupied, icon, x, y);
                }
            }
        }
        if (visible.Count == 0) warnings.Add("当前没有预设图标被映射到已连接屏幕；此计划只会尝试收纳未映射屏幕的项目。");
        if (preset.Screens.Any(s => s.IsGrid)) warnings.Add("历史网格已按当前屏幕和实际网格基准换算；历史绝对像素位置仍未据此确认。");
        if (preset.IconSize == 0) warnings.Add("历史图标大小未知，本次使用当前图标大小及经过校验的网格间距。");
        var currentIds = current.Icons.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int missing = visible.Concat(offscreen).Count(i => !currentIds.Contains(i.Id));
        if (missing > 0) warnings.Add($"预设有 {missing} 个图标当前不在桌面上，可能已收纳、移动、改名或删除；不会因此移动无关项目。");
        return new CollectionProjectionResult(visible, offscreen, warnings);
    }

    private static bool TryMatchConfirmedPair(IReadOnlyList<RecoveredGrid> grids,
        ConfirmedMode primary, ConfirmedMode secondary, out int primaryGridIndex)
    {
        primaryGridIndex = -1;
        if (grids.Count != 2) return false;
        if (primary.Width is < 1 or > 131072 || primary.Height is < 1 or > 131072
            || secondary.Width is < 1 or > 131072 || secondary.Height is < 1 or > 131072)
            return false;
        var g0 = grids[0];
        var g1 = grids[1];
        if (g0 is null || g1 is null || g0.Columns < 1 || g0.Rows < 1 || g1.Columns < 1 || g1.Rows < 1)
            return false;
        int cmpW = primary.Width.CompareTo(secondary.Width);
        int cmpH = primary.Height.CompareTo(secondary.Height);
        static bool Matches(RecoveredGrid p, RecoveredGrid s, int expectedW, int expectedH) =>
            (expectedW == 0 ? p.Columns == s.Columns : p.Columns.CompareTo(s.Columns) == expectedW)
            && (expectedH == 0 ? p.Rows == s.Rows : p.Rows.CompareTo(s.Rows) == expectedH);
        bool g0IsPrimary = Matches(g0, g1, cmpW, cmpH);
        bool g1IsPrimary = Matches(g1, g0, cmpW, cmpH);
        if (g0IsPrimary == g1IsPrimary) return false;
        primaryGridIndex = g0IsPrimary ? g0.Index : g1.Index;
        return true;
    }

    private static void AddTarget(List<DesktopIcon> targets, HashSet<(int X, int Y)> occupied, CollectionIcon icon, int x, int y)
    {
        if (!occupied.Add((x, y))) throw Bad("不同预设图标换算到了同一位置，请检查屏幕对应关系。");
        targets.Add(new DesktopIcon(icon.Id, icon.Name, x, y));
    }

    private static (int X, int Y)? SourceSpacing(DesktopSnapshot snapshot, string? notes)
    {
        if (snapshot.GridSpacingX > 0 && snapshot.GridSpacingY > 0)
            return (snapshot.GridSpacingX, snapshot.GridSpacingY);
        if (string.IsNullOrEmpty(notes)) return null;
        // Only the app's explicit metric sentence is accepted; screen resolutions elsewhere
        // in notes must never be treated as grid spacing.
        var match = Regex.Match(notes, @"当前间距\s*(\d{1,4})\s*[×xX]\s*(\d{1,4})(?=\s*[，；。]|\s*$)",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (match.Success && int.TryParse(match.Groups[1].Value, out int x)
            && int.TryParse(match.Groups[2].Value, out int y) && x is >= 8 and <= 4096 && y is >= 8 and <= 4096)
            return (x, y);
        return null;
    }

    private static CollectionScreen AttachSourceGrid(CollectionScreen screen, (int X, int Y)? declared,
        bool snapToGrid)
    {
        var result = screen with { SourceSnapToGrid = snapToGrid };
        if (screen.Icons.Count == 0) return result;
        var spacing = declared;
        if (spacing is not { X: >= 8 and <= 4096, Y: >= 8 and <= 4096 } step) return result;
        int originX = screen.HasSourceWorkArea ? screen.SourceWorkOffsetX : 0;
        int originY = screen.HasSourceWorkArea ? screen.SourceWorkOffsetY : 0;
        int anchorX = Mod(Exact(screen.Icons[0].X) - originX, step.X);
        int anchorY = Mod(Exact(screen.Icons[0].Y) - originY, step.Y);
        if (screen.Icons.Any(i => Mod(Exact(i.X) - originX, step.X) != anchorX
            || Mod(Exact(i.Y) - originY, step.Y) != anchorY))
            return result;
        return result with
        {
            SourceSpacingX = step.X, SourceSpacingY = step.Y, SourceAnchorX = anchorX, SourceAnchorY = anchorY,
            HasSourceGrid = true
        };
    }

    private static (int X, int Y) ResolvePixelAnchor(DesktopSnapshot current, MonitorState actual, Rectangle work,
        (int X, int Y) spacing, IReadOnlyDictionary<string, Rectangle> workAreas,
        CollectionScreen source, List<string> warnings)
    {
        var samples = current.Icons.Where(i => work.Contains(i.X, i.Y)).DistinctBy(i => (i.X, i.Y)).ToArray();
        if (samples.Length >= 2)
        {
            if (TryStrictAnchorFromSamples(samples, work, spacing, out var direct))
                return direct;
            throw Bad("当前屏幕缺少至少两个基准一致、位置不同的图标，无法安全核验网格；请先核对图标网格后重试。");
        }
        // Empty or 1-icon monitor (e.g. a freshly reconnected secondary screen): borrow phase from
        // another connected monitor with the same DPI that has a strict-majority grid baseline.
        foreach (var other in current.Monitors
            .Where(m => !string.Equals(m.Device, actual.Device, StringComparison.OrdinalIgnoreCase) && m.Dpi == actual.Dpi)
            .OrderByDescending(m => m.Primary))
        {
            var otherWork = TryGetWorkArea(workAreas, other, out var mappedWork) ? mappedWork : other.GetEffectiveWorkArea();
            var otherSamples = current.Icons.Where(i => otherWork.Contains(i.X, i.Y)).DistinctBy(i => (i.X, i.Y)).ToArray();
            if (TryStrictAnchorFromSamples(otherSamples, otherWork, spacing, out var borrowed))
            {
                warnings.Add($"所选屏幕当前图标不足 2 个，已借用同缩放屏幕的工作区网格基准（{borrowed.X}, {borrowed.Y}）；应用后请检查图标位置。");
                return borrowed;
            }
        }
        // Fallback when no same-DPI reference screen has a baseline: reuse source work-area phase if spacing matches.
        if (source.SourceSnapToGrid && source.HasSourceGrid
            && source.SourceSpacingX == spacing.X && source.SourceSpacingY == spacing.Y)
        {
            int workOffX = work.X - actual.X;
            int workOffY = work.Y - actual.Y;
            var fallback = source.HasSourceWorkArea
                ? (source.SourceAnchorX, source.SourceAnchorY)
                : (Mod(source.SourceAnchorX - workOffX, spacing.X), Mod(source.SourceAnchorY - workOffY, spacing.Y));
            warnings.Add($"所选屏幕当前图标不足 2 个且无同缩放参考屏，已沿用预设工作区网格基准（{fallback.Item1}, {fallback.Item2}）；应用后请检查图标位置。");
            return fallback;
        }
        throw Bad("当前屏幕缺少至少两个基准一致、位置不同的图标，无法安全核验网格；请先核对图标网格后重试。");
    }

    private static bool TryStrictAnchorFromSamples(DesktopIcon[] samples, Rectangle work,
        (int X, int Y) spacing, out (int X, int Y) anchor)
    {
        anchor = default;
        if (samples.Length < 2) return false;
        var groups = samples.GroupBy(i => (X: Mod(i.X - work.X, spacing.X), Y: Mod(i.Y - work.Y, spacing.Y)))
            .OrderByDescending(group => group.Count()).ToArray();
        if (groups.Length == 0 || groups[0].Count() < 2 || groups[0].Count() * 2 <= samples.Length
            || (groups.Length > 1 && groups[0].Count() == groups[1].Count()))
            return false;
        anchor = groups[0].Key;
        return true;
    }

    private static bool TryGetWorkArea(IReadOnlyDictionary<string, Rectangle> areas, MonitorState monitor, out Rectangle area)
    {
        foreach (var pair in areas)
        {
            if (!string.Equals(pair.Key, monitor.Device, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = pair.Value;
            if (candidate.Width > 0 && candidate.Height > 0 && candidate.X >= monitor.X && candidate.Y >= monitor.Y
                && (long)candidate.X + candidate.Width <= (long)monitor.X + monitor.Width
                && (long)candidate.Y + candidate.Height <= (long)monitor.Y + monitor.Height)
            {
                area = candidate;
                return true;
            }
            break;
        }
        area = default;
        return false;
    }

    private static Rectangle GetWorkArea(IReadOnlyDictionary<string, Rectangle> areas, MonitorState monitor)
    {
        if (TryGetWorkArea(areas, monitor, out var area)) return area;
        throw Bad("无法确认所选屏幕的工作区，请刷新显示器。");
    }

    private static bool ModesMatch(CollectionScreen source, MonitorState target) =>
        (source.Width == 0 || source.Width == target.Width) && (source.Height == 0 || source.Height == target.Height)
        && (source.Dpi == 0 ? source.IsGrid && target.Dpi == 96 : source.Dpi == target.Dpi);

    private static bool Contains(MonitorState m, int x, int y) => x >= m.X && y >= m.Y
        && (long)x < (long)m.X + m.Width && (long)y < (long)m.Y + m.Height;
    private static int Mod(int value, int divisor) => (value % divisor + divisor) % divisor;
    private static int Exact(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value - Math.Round(value)) > 0.001 || value < int.MinValue || value > int.MaxValue)
            throw Bad("图标位置不能精确转换为像素坐标。");
        return (int)Math.Round(value);
    }

    private static void ValidatePreset(CollectionPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        if (string.IsNullOrWhiteSpace(preset.Name) || preset.Name.Length > 500
            || preset.Screens is null || preset.Screens.Count is < 1 or > 16
            || preset.IconSize is < 0 or > 1024 || preset.IconSize is > 0 and < 8)
            throw Bad("收纳预设的名称、屏幕或图标大小无效。");
        var screenKeys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var screen in preset.Screens)
        {
            if (screen is null || string.IsNullOrWhiteSpace(screen.Key) || !screenKeys.Add(screen.Key)
                || string.IsNullOrWhiteSpace(screen.Label) || screen.Icons is null
                || screen.Width is < 0 or > 131072 || screen.Height is < 0 or > 131072
                || (screen.Width == 0) != (screen.Height == 0)
                || (screen.Dpi != 0 && screen.Dpi is < 48 or > 960)) throw Bad("收纳预设的屏幕信息无效。");
            if (screen.IsGrid)
            {
                if (screen.Columns is < 1 or > 4096 || screen.Rows is < 1 or > 4096)
                    throw Bad("历史网格行列数无效。");
            }
            else if (screen.Width < 1 || screen.Height < 1 || screen.Dpi == 0 || preset.IconSize == 0)
                throw Bad("普通像素预设缺少已知的分辨率、缩放或图标大小。");
            if (screen.HasSourceWorkArea && (screen.SourceWorkOffsetX < 0 || screen.SourceWorkOffsetX >= screen.Width
                || screen.SourceWorkOffsetY < 0 || screen.SourceWorkOffsetY >= screen.Height))
                throw Bad("预设的原始工作区偏移无效。");
            if (screen.HasSourceGrid && (screen.SourceSpacingX is < 8 or > 4096 || screen.SourceSpacingY is < 8 or > 4096
                || screen.SourceAnchorX < 0 || screen.SourceAnchorX >= screen.SourceSpacingX
                || screen.SourceAnchorY < 0 || screen.SourceAnchorY >= screen.SourceSpacingY))
                throw Bad("预设的原始网格间距或基准无效。");
            int srcOriginX = screen.HasSourceWorkArea ? screen.SourceWorkOffsetX : 0;
            int srcOriginY = screen.HasSourceWorkArea ? screen.SourceWorkOffsetY : 0;
            var cells = new HashSet<(double X, double Y)>();
            foreach (var icon in screen.Icons)
            {
                if (icon is null || string.IsNullOrWhiteSpace(icon.Id) || icon.Id.Length > 32768 || icon.Id.Contains('\0')
                    || icon.Name is null || icon.Name.Length > 8192 || icon.Name.Contains('\0')
                    || !ids.Add(icon.Id) || ids.Count > MaxIcons || !double.IsFinite(icon.X) || !double.IsFinite(icon.Y)
                    || icon.X < 0 || icon.Y < 0 || !cells.Add((icon.X, icon.Y)))
                    throw Bad("收纳预设包含无效坐标、重复图标标识或重复位置。");
                double width = screen.IsGrid ? screen.Columns : screen.Width;
                double height = screen.IsGrid ? screen.Rows : screen.Height;
                if (icon.X >= width || icon.Y >= height) throw Bad("收纳预设图标越过所属屏幕的边界。");
                if (!screen.IsGrid) { _ = Exact(icon.X); _ = Exact(icon.Y); }
                if (screen.HasSourceGrid && (Mod(Exact(icon.X) - srcOriginX, screen.SourceSpacingX) != screen.SourceAnchorX
                    || Mod(Exact(icon.Y) - srcOriginY, screen.SourceSpacingY) != screen.SourceAnchorY))
                    throw Bad("预设像素坐标与声明的原始网格不一致。");
            }
        }
    }

    private static void ValidateCurrentShape(DesktopSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateMonitors(snapshot.Monitors);
        if (snapshot.IconSize is < 8 or > 1024 || snapshot.Icons is null || snapshot.Icons.Count > MaxIcons)
            throw Bad("桌面快照的图标列表或大小无效。");
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var icon in snapshot.Icons)
            if (icon is null || string.IsNullOrWhiteSpace(icon.Id) || icon.Id.Length > 32768 || icon.Id.Contains('\0')
                || icon.Name is null || icon.Name.Length > 8192 || icon.Name.Contains('\0') || !identities.Add(icon.Id))
                throw Bad("桌面快照包含无效或重复的图标标识。");
    }

    private static void ValidateMonitors(IReadOnlyList<MonitorState>? monitors)
    {
        if (monitors is null || monitors.Count is < 1 or > 16) throw Bad("活动屏幕数量无效。");
        var devices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var monitor in monitors)
        {
            if (monitor is null || string.IsNullOrWhiteSpace(monitor.Device) || !devices.Add(monitor.Device)
                || monitor.Width is < 1 or > 131072 || monitor.Height is < 1 or > 131072
                || monitor.Dpi is < 48 or > 960 || monitor.X is < -1000000 or > 1000000 || monitor.Y is < -1000000 or > 1000000)
                throw Bad("活动屏幕的标识、位置、分辨率或缩放无效。");
            if (monitor.HasWorkArea && (monitor.WorkX < monitor.X || monitor.WorkY < monitor.Y
                || (long)monitor.WorkX + monitor.WorkWidth > (long)monitor.X + monitor.Width
                || (long)monitor.WorkY + monitor.WorkHeight > (long)monitor.Y + monitor.Height))
                throw Bad("活动屏幕的工作区超出屏幕边界。");
        }
    }

    private static InvalidDataException Bad(string message) => new(message);

    private sealed class RecoveredRecord
    {
        public string Kind { get; set; } = "";
        public string SourceSha256 { get; set; } = "";
        public int RecordIndex { get; set; }
        public int RecordOffset { get; set; }
        public int RecordEnd { get; set; }
        public bool NotYetAnAbsolutePixelSnapshot { get; set; }
        public int IconSize { get; set; }
        public List<RecoveredGrid>? Grids { get; set; }
        public Confirmation? UserConfirmation { get; set; }
    }
    private sealed class RecoveredGrid
    {
        public int Index { get; set; }
        public int Columns { get; set; }
        public int Rows { get; set; }
        public List<RecoveredIcon>? Icons { get; set; }
    }
    private sealed class RecoveredIcon
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public double Column { get; set; }
        public double Row { get; set; }
    }
    private sealed class Confirmation
    {
        public bool GridArrangementConfirmedByUser { get; set; }
        public ConfirmedMode? Primary { get; set; }
        public ConfirmedMode? Secondary { get; set; }
    }
    private sealed class ConfirmedMode
    {
        public int Width { get; set; }
        public int Height { get; set; }
    }
}
