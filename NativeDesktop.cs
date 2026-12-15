using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopLayoutVault;

/// <summary>Coordinates are physical screen coordinates, including negative monitor origins.</summary>
public sealed record DesktopIcon(string Id, string Name, int X, int Y);
public sealed record MonitorState(string Device, int X, int Y, int Width, int Height, bool Primary, int Dpi = 96)
{
    public int WorkX { get; init; }
    public int WorkY { get; init; }
    public int WorkWidth { get; init; }
    public int WorkHeight { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasWorkArea => WorkWidth > 0 && WorkHeight > 0;
    public Rectangle GetEffectiveWorkArea() => HasWorkArea
        ? new Rectangle(WorkX, WorkY, WorkWidth, WorkHeight)
        : new Rectangle(X, Y, Width, Height);
}
public sealed record DesktopSnapshot(List<DesktopIcon> Icons, List<MonitorState> Monitors, int IconSize, uint FolderFlags)
{
    /// <summary>Zero means an older snapshot did not record the grid spacing.</summary>
    public int GridSpacingX { get; init; }
    public int GridSpacingY { get; init; }
}
/// <summary>Moved is the number verified at the requested target, including already-correct items.</summary>
public sealed record RestoreResult(int Matched, int Moved, int Missing, int Skipped, string Details);

/// <summary>
/// Uses the documented Shell view COM API, without injecting code or reading Explorer memory.
/// References: IFolderView.GetItemPosition, SelectAndPositionItems, IShellWindows.FindWindowSW,
/// SHCreateItemWithParent; COM vtable order follows the installed Windows SDK headers.
/// </summary>
public static class NativeDesktop
{
    public static List<MonitorState> GetMonitors()
    {
        var result = new List<MonitorState>();
        int nativeError = 0;
        EnumMonitorProc callback = (IntPtr monitor, IntPtr hdc, ref Rect bounds, IntPtr data) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = string.Empty };
            if (!GetMonitorInfo(monitor, ref info))
            {
                nativeError = Marshal.GetLastWin32Error();
                return false;
            }
            // Prefer shcore.dll!GetDpiForMonitor (zero window creation/destruction churn).
            // Fall back to a 1x1 hidden STATIC window only if GetDpiForMonitor is unavailable or fails.
            uint dpi = 0;
            try
            {
                if (GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX is >= 48 and <= 960)
                    dpi = dpiX;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            if (dpi == 0)
            {
                IntPtr dpiWindow = CreateWindowEx(0x80, "STATIC", string.Empty, 0x80000000,
                    info.Monitor.Left + 1, info.Monitor.Top + 1, 1, 1,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (dpiWindow == IntPtr.Zero)
                {
                    nativeError = Marshal.GetLastWin32Error();
                    return false;
                }
                try { dpi = GetDpiForWindow(dpiWindow); }
                finally { DestroyWindow(dpiWindow); }
            }
            if (dpi == 0)
            {
                nativeError = 87; // ERROR_INVALID_PARAMETER; never assume 96 when the query failed.
                return false;
            }
            result.Add(new MonitorState(info.Device, info.Monitor.Left, info.Monitor.Top,
                info.Monitor.Right - info.Monitor.Left, info.Monitor.Bottom - info.Monitor.Top,
                (info.Flags & 1) != 0, (int)dpi)
            {
                WorkX = info.Work.Left,
                WorkY = info.Work.Top,
                WorkWidth = info.Work.Right - info.Work.Left,
                WorkHeight = info.Work.Bottom - info.Work.Top
            });
            return true;
        };
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero) || nativeError != 0)
            throw new Win32Exception(nativeError != 0 ? nativeError : Marshal.GetLastWin32Error());
        if (result.Count == 0) throw new InvalidOperationException("未检测到活动显示器。");
        return result.OrderBy(m => m.X).ThenBy(m => m.Y).ThenBy(m => m.Device, StringComparer.Ordinal).ToList();
    }

    public static bool TopologyMatches(IReadOnlyList<MonitorState> first, IReadOnlyList<MonitorState> second)
    {
        // Device names can be reassigned after reconnecting. Geometry and primary status define the layout.
        static string Key(MonitorState m) => $"{m.X},{m.Y},{m.Width},{m.Height},{m.Primary},{m.Dpi}";
        return first.Count == second.Count && first.Select(Key).Order(StringComparer.Ordinal)
            .SequenceEqual(second.Select(Key).Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    public static (int X, int Y) GetGridSpacing()
    {
        EnsureSta();
        using var desktop = DesktopConnection.Open();
        var spacing = new Point(0, 0);
        desktop.View.GetSpacing(ref spacing).Check("读取桌面网格间距");
        if (spacing.X <= 0 || spacing.Y <= 0)
            throw new InvalidOperationException("桌面返回了无效的图标网格间距。");
        return (spacing.X, spacing.Y);
    }

    public static DesktopSnapshot Capture()
    {
        EnsureSta();
        var monitors = GetMonitors();
        using var desktop = DesktopConnection.Open();
        var entries = desktop.ReadItems();
        try
        {
            desktop.View.GetCurrentFolderFlags(out uint flags).Check("读取桌面排列选项");
            desktop.View.GetViewModeAndIconSize(out _, out int iconSize).Check("读取桌面图标大小");
            var spacing = new Point(0, 0);
            desktop.View.GetSpacing(ref spacing).Check("读取桌面网格间距");
            if (spacing.X <= 0 || spacing.Y <= 0)
                throw new InvalidOperationException("桌面返回了无效的图标网格间距。");
            var origin = desktop.GetOrigin();
            var icons = entries.Select(entry =>
            {
                desktop.View.GetItemPosition(entry.Pidl, out Point position).Check("读取图标位置");
                return new DesktopIcon(entry.Id, entry.Name, checked(position.X + origin.X), checked(position.Y + origin.Y));
            }).ToList();
            if (!TopologyMatches(monitors, GetMonitors()))
                throw new InvalidOperationException("显示器配置正在变化，请等待几秒后重新保存。");
            desktop.View.ItemCount(2, out int finalCount).Check("检查桌面图标数量");
            if (finalCount != entries.Count || desktop.GetOrigin() != origin)
                throw new InvalidOperationException("桌面内容正在变化，请稍后重新保存。");
            return new DesktopSnapshot(icons, monitors, iconSize, flags)
            {
                GridSpacingX = spacing.X,
                GridSpacingY = spacing.Y
            };
        }
        finally { FreeItems(entries); }
    }

    public static RestoreResult Restore(DesktopSnapshot snapshot, bool allowTopologyMismatch = false,
        bool verifyOnly = false, bool checkCollisions = false, bool skipOffscreen = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        EnsureSta();
        var monitors = GetMonitors();
        if (!allowTopologyMismatch && !TopologyMatches(snapshot.Monitors, monitors))
            throw new InvalidOperationException("当前显示器数量、分辨率、位置、主屏或缩放与此布局不一致。请接回相应显示器并恢复原显示设置后再恢复。");
        if (snapshot.Icons.Count == 0) throw new InvalidOperationException("布局中没有图标位置。");
        if (snapshot.Icons.Any(i => string.IsNullOrWhiteSpace(i.Id)) ||
            snapshot.Icons.Select(i => i.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != snapshot.Icons.Count)
            throw new InvalidOperationException("布局包含空白或重复的图标标识，无法安全恢复。");
        using var desktop = DesktopConnection.Open();
        int autoArrange = desktop.View.GetAutoArrange();
        autoArrange.Check("读取自动排列状态");
        if (autoArrange == 0)
            throw new InvalidOperationException("桌面已启用“自动排列图标”。请在桌面右键 → 查看中取消该选项后再恢复。");
        desktop.View.GetViewModeAndIconSize(out _, out int currentSize).Check("读取当前图标大小");
        if (snapshot.IconSize > 0 && currentSize != snapshot.IconSize)
            throw new InvalidOperationException($"当前图标大小为 {currentSize}，保存时为 {snapshot.IconSize}。请先调整为保存时的图标大小后再恢复。");

        var entries = desktop.ReadItems();
        try
        {
            var byId = entries.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            var origin = desktop.GetOrigin();
            var currentPositions = new Dictionary<string, System.Drawing.Point>(entries.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                desktop.View.GetItemPosition(entry.Pidl, out Point currentPoint).Check("读取恢复前位置");
                currentPositions.Add(entry.Id, new System.Drawing.Point(checked(currentPoint.X + origin.X), checked(currentPoint.Y + origin.Y)));
            }
            int effectiveIconSize = snapshot.IconSize > 0 ? snapshot.IconSize : currentSize;
            var targets = new List<(ShellEntry Entry, Point Target)>();
            int missing = 0, skipped = 0, changed = 0;
            foreach (var icon in snapshot.Icons)
            {
                if (!byId.TryGetValue(icon.Id, out var entry)) { missing++; continue; }
                if (!IsWithinMonitorBounds(icon.X, icon.Y, monitors, effectiveIconSize)) { skipped++; continue; }
                var target = new Point(checked(icon.X - origin.X), checked(icon.Y - origin.Y));
                var beforePhysical = currentPositions[entry.Id];
                if (beforePhysical.X != icon.X || beforePhysical.Y != icon.Y) changed++;
                targets.Add((entry, target));
            }
            if (!allowTopologyMismatch && !skipOffscreen && skipped > 0)
                throw new InvalidOperationException($"此布局有 {skipped} 个图标位于当前显示区域之外，已取消恢复。");
            if (targets.Count == 0)
                return new RestoreResult(0, 0, missing, skipped, "没有可恢复的同名标识图标；未移动桌面图标。");
            if (!TopologyMatches(monitors, GetMonitors()) || desktop.GetOrigin() != origin)
                throw new InvalidOperationException("显示器配置正在变化，已取消恢复，请稍后重试。");
            if (checkCollisions)
                CheckExternalCollisions(desktop, entries, currentPositions, targets, origin, currentSize);
            ValidateCurrentGrid(desktop, currentPositions, targets, monitors, origin);
            if (verifyOnly)
            {
                int alreadyAtTarget = targets.Count(t =>
                    desktop.View.GetItemPosition(t.Entry.Pidl, out var actual) >= 0 && actual == t.Target);
                return new RestoreResult(targets.Count, alreadyAtTarget, missing, skipped,
                    $"仅核对恢复流程，未移动任何图标。已匹配 {targets.Count} 个，当前位置符合 {alreadyAtTarget} 个；缺失 {missing} 个，屏幕外跳过 {skipped} 个。");
            }
            if (changed == 0)
                return new RestoreResult(targets.Count, targets.Count, missing, skipped,
                    $"{targets.Count} 个匹配图标的位置均已正确，无需移动；缺失 {missing} 个，屏幕外跳过 {skipped} 个。");

            var pidls = targets.Select(t => t.Entry.Pidl).ToArray();
            var points = targets.Select(t => t.Target).ToArray();
            // POSITIONITEM | NOSTATECHANGE: position without altering selection/focus.
            desktop.View.SelectAndPositionItems((uint)targets.Count, pidls, points, 0x80000080).Check("恢复图标位置");
            int verified = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) Thread.Sleep(100);
                verified = targets.Count(t => desktop.View.GetItemPosition(t.Entry.Pidl, out var actual) >= 0 && actual == t.Target);
                if (verified == targets.Count) break;
            }
            string details = $"已匹配 {targets.Count} 个图标，确认到位 {verified} 个（其中 {changed} 个原位置不同）；缺失 {missing} 个，屏幕外跳过 {skipped} 个。";
            if (verified != targets.Count)
                details += " 部分位置未通过核对；请检查桌面“与网格对齐”、缩放和图标大小设置，必要时使用恢复前备份撤销。";
            return new RestoreResult(targets.Count, verified, missing, skipped, details);
        }
        finally { FreeItems(entries); }
    }

    private static void CheckExternalCollisions(DesktopConnection desktop, List<ShellEntry> entries,
        IReadOnlyDictionary<string, System.Drawing.Point> currentPositions,
        List<(ShellEntry Entry, Point Target)> targets, Point origin, int currentSize)
    {
        desktop.View.GetCurrentFolderFlags(out uint flags).Check("检查桌面排列选项");
        int radiusX = currentSize, radiusY = currentSize;
        if ((flags & 0x4) != 0)
        {
            var spacing = new Point(0, 0);
            desktop.View.GetSpacing(ref spacing).Check("检查桌面网格间距");
            if (spacing.X > 0 && spacing.Y > 0)
            {
                radiusX = spacing.X;
                radiusY = spacing.Y;
            }
        }
        var targetIds = targets.Select(t => t.Entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var externalEntries = entries.Where(e => !targetIds.Contains(e.Id)).ToArray();
        if (externalEntries.Length == 0) return;
        var conflicts = new List<string>();
        foreach (var target in targets)
        {
            int physX = checked(target.Target.X + origin.X);
            int physY = checked(target.Target.Y + origin.Y);
            var hit = externalEntries.FirstOrDefault(ext =>
            {
                var ep = currentPositions[ext.Id];
                return Math.Abs((long)ep.X - physX) < radiusX && Math.Abs((long)ep.Y - physY) < radiusY;
            });
            if (hit is not null)
                conflicts.Add($"“{target.Entry.Name}”与“{hit.Name}”");
        }
        if (conflicts.Count > 0)
        {
            string sample = string.Join("、", conflicts.Take(5));
            string more = conflicts.Count > 5 ? $" 等共 {conflicts.Count} 处" : "";
            throw new InvalidOperationException($"目标位置与快照外桌面现有图标重叠（{sample}{more}）。请先移开重叠图标后再恢复；本次尚未移动任何图标。");
        }
    }

    private static void ValidateCurrentGrid(DesktopConnection desktop,
        IReadOnlyDictionary<string, System.Drawing.Point> currentPositions,
        List<(ShellEntry Entry, Point Target)> targets, IReadOnlyList<MonitorState> monitors, Point origin)
    {
        desktop.View.GetCurrentFolderFlags(out uint flags).Check("核对当前桌面排列选项");
        if ((flags & 0x4) == 0) return; // Free positioning must retain its original pixel semantics.
        var spacing = new Point(0, 0);
        desktop.View.GetSpacing(ref spacing).Check("核对当前桌面网格间距");
        if (spacing.X <= 0 || spacing.Y <= 0)
            throw new InvalidOperationException("当前桌面网格间距无法核验，尚未移动图标。");
        var physicalTargets = targets.Select(t => (t.Entry.Id,
            new System.Drawing.Point(checked(t.Target.X + origin.X), checked(t.Target.Y + origin.Y)))).ToList();
        ValidateGridTargets(currentPositions, physicalTargets, monitors, (spacing.X, spacing.Y));
    }

    internal static void ValidateGridTargets(
        IReadOnlyDictionary<string, System.Drawing.Point> currentPositions,
        IReadOnlyList<(string Id, System.Drawing.Point Target)> targets,
        IReadOnlyList<MonitorState> monitors,
        (int X, int Y) spacing)
    {
        ArgumentNullException.ThrowIfNull(currentPositions);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(monitors);
        if (spacing.X <= 0 || spacing.Y <= 0)
            throw new InvalidOperationException("当前桌面网格间距无法核验，尚未移动图标。");

        static int Mod(int value, int step) => (value % step + step) % step;
        static bool Contains(MonitorState monitor, System.Drawing.Point point) => point.X >= monitor.X && point.Y >= monitor.Y
            && (long)point.X < (long)monitor.X + monitor.Width && (long)point.Y < (long)monitor.Y + monitor.Height;

        foreach (var monitor in monitors)
        {
            var samples = currentPositions.Values.Where(point => Contains(monitor, point)).Distinct().ToArray();
            var phases = samples.GroupBy(point => (
                    X: Mod(point.X - monitor.X, spacing.X), Y: Mod(point.Y - monitor.Y, spacing.Y)))
                .OrderByDescending(group => group.Count()).ToArray();
            // Require at least two aligned reference icons forming a strict majority; never lock phase from a lone icon.
            if (phases.Length == 0 || phases[0].Count() < 2 || phases[0].Count() * 2 <= samples.Length
                || (phases.Length > 1 && phases[0].Count() <= phases[1].Count()))
                continue;
            var phase = phases[0].Key;
            foreach (var (id, physical) in targets)
            {
                if (!Contains(monitor, physical)) continue;
                if (currentPositions.TryGetValue(id, out var existing) && existing == physical) continue;
                if (Mod(physical.X - monitor.X, spacing.X) == phase.X
                    && Mod(physical.Y - monitor.Y, spacing.Y) == phase.Y) continue;
                throw new InvalidOperationException(
                    $"预设位置与当前网格间距不兼容（当前 {spacing.X}×{spacing.Y}）。桌面已启用“与网格对齐”，这些位置会被 Windows 吸附到其他坐标。请使用“应用当前屏幕并收纳外屏”适配预设网格后重试。本次尚未移动任何图标。");
            }
        }
    }

    public static bool IsOnMonitor(int x, int y, IReadOnlyList<MonitorState> monitors) =>
        monitors.Any(m => x >= m.X && y >= m.Y && (long)x < (long)m.X + m.Width && (long)y < (long)m.Y + m.Height);

    public static bool IsWithinMonitorBounds(int x, int y, IReadOnlyList<MonitorState> monitors, int iconSize)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        if (IsOnMonitor(x, y, monitors)) return true;
        if (iconSize <= 0) return false;
        foreach (var monitor in monitors)
        {
            if (IntersectionArea(x, y, iconSize, monitor) > 0) return true;
        }
        return false;
    }

    public static MonitorState? FindOwnerMonitor(int x, int y, IReadOnlyList<MonitorState> monitors, int iconSize)
    {
        ArgumentNullException.ThrowIfNull(monitors);
        MonitorState? strictMatch = null;
        int strictCount = 0;
        foreach (var monitor in monitors)
        {
            if (x >= monitor.X && y >= monitor.Y
                && (long)x < (long)monitor.X + monitor.Width && (long)y < (long)monitor.Y + monitor.Height)
            {
                strictMatch = monitor;
                strictCount++;
            }
        }
        if (strictCount == 1) return strictMatch;
        if (strictCount > 1 || iconSize <= 0) return null;

        MonitorState? best = null;
        long bestArea = 0;
        bool tie = false;
        foreach (var monitor in monitors)
        {
            long area = IntersectionArea(x, y, iconSize, monitor);
            if (area <= 0) continue;
            if (area > bestArea)
            {
                best = monitor;
                bestArea = area;
                tie = false;
            }
            else if (area == bestArea)
            {
                tie = true;
            }
        }
        return tie ? null : best;
    }

    private static long IntersectionArea(int x, int y, int iconSize, MonitorState monitor)
    {
        long left = Math.Max((long)x, monitor.X);
        long right = Math.Min((long)x + iconSize, (long)monitor.X + monitor.Width);
        long top = Math.Max((long)y, monitor.Y);
        long bottom = Math.Min((long)y + iconSize, (long)monitor.Y + monitor.Height);
        if (right <= left || bottom <= top) return 0;
        return (right - left) * (bottom - top);
    }

    private static void EnsureSta()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("桌面接口必须在 STA 线程中调用。");
    }

    private static void Check(this int hr, string operation)
    {
        if (hr < 0) throw new InvalidOperationException($"{operation}失败（0x{hr:X8}）：{Marshal.GetExceptionForHR(hr)?.Message}");
    }
    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }
    private static void FreeItems(List<ShellEntry> entries)
    {
        foreach (var entry in entries) Marshal.FreeCoTaskMem(entry.Pidl);
    }
    private sealed record ShellEntry(IntPtr Pidl, string Id, string Name);

    private sealed class DesktopConnection : IDisposable
    {
        private object? shellWindows;
        private object? dispatch;
        private object? browser;
        private object? shellView;
        private IntPtr folder;
        private IntPtr listWindow;
        public IFolderView2 View { get; private set; } = null!;

        public static DesktopConnection Open()
        {
            var result = new DesktopConnection();
            try
            {
                var clsid = new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
                result.shellWindows = Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)
                    ?? throw new InvalidOperationException("无法连接 Windows 桌面。");
                object location = 0, root = 0;
                ((IShellWindows)result.shellWindows).FindWindowSW(ref location, ref root, 8, out _, 1, out object desktopDispatch)
                    .Check("查找 Windows 桌面");
                result.dispatch = desktopDispatch ?? throw new InvalidOperationException("Windows 桌面尚未就绪，请稍后重试。");
                var service = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
                var browserId = typeof(IShellBrowser).GUID;
                ((IServiceProvider)result.dispatch).QueryService(ref service, ref browserId, out IntPtr browserPtr)
                    .Check("连接桌面浏览器");
                try { result.browser = Marshal.GetObjectForIUnknown(browserPtr); }
                finally { Marshal.Release(browserPtr); }
                ((IShellBrowser)result.browser).QueryActiveShellView(out object shellView).Check("获取桌面视图");
                result.shellView = shellView;
                result.View = (IFolderView2)shellView;
                var folderId = new Guid("000214E6-0000-0000-C000-000000000046");
                result.View.GetFolder(ref folderId, out result.folder).Check("获取桌面文件夹");
                ((IShellViewWindow)shellView).GetWindow(out IntPtr viewWindow).Check("获取桌面窗口");
                var className = new StringBuilder(128);
                GetClassName(viewWindow, className, className.Capacity);
                if (className.ToString() == "SysListView32") result.listWindow = viewWindow;
                else
                {
                    EnumChildProc callback = (child, _) =>
                    {
                        var childClass = new StringBuilder(128);
                        GetClassName(child, childClass, childClass.Capacity);
                        if (childClass.ToString() != "SysListView32") return true;
                        result.listWindow = child;
                        return false;
                    };
                    EnumChildWindows(viewWindow, callback, IntPtr.Zero);
                }
                if (result.listWindow == IntPtr.Zero)
                    throw new InvalidOperationException("未找到标准 Windows 桌面图标视图。请确认资源管理器正在运行且桌面图标已显示。");
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        public Point GetOrigin()
        {
            var point = new Point(0, 0);
            if (!ClientToScreen(listWindow, ref point)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return point;
        }

        public List<ShellEntry> ReadItems()
        {
            View.ItemCount(2, out int count).Check("读取桌面图标数量"); // SVGIO_ALLVIEW
            if (count < 0 || count > 50000) throw new InvalidOperationException("桌面返回了无效的图标数量。");
            var entries = new List<ShellEntry>(count);
            try
            {
                for (int index = 0; index < count; index++)
                {
                    View.Item(index, out IntPtr pidl).Check("读取桌面图标");
                    if (pidl == IntPtr.Zero) throw new InvalidOperationException("桌面图标正在变化，请稍后重试。");
                    bool stored = false;
                    try
                    {
                        var itemId = typeof(IShellItem).GUID;
                        SHCreateItemWithParent(IntPtr.Zero, folder, pidl, ref itemId, out IShellItem item).Check("读取图标标识");
                        try
                        {
                            var id = GetName(item, 0x80028000); // SIGDN_DESKTOPABSOLUTEPARSING, includes shell GUIDs
                            var name = GetName(item, 0);
                            entries.Add(new ShellEntry(pidl, id, name));
                            stored = true;
                        }
                        finally { Release(item); }
                    }
                    finally { if (!stored) Marshal.FreeCoTaskMem(pidl); }
                }
                if (entries.Select(e => e.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
                    throw new InvalidOperationException("桌面返回了重复图标标识，已停止读取，请刷新桌面后重试。");
                return entries;
            }
            catch { FreeItems(entries); throw; }
        }

        private static string GetName(IShellItem item, uint type)
        {
            item.GetDisplayName(type, out IntPtr text).Check("读取图标名称");
            try { return Marshal.PtrToStringUni(text) ?? throw new InvalidOperationException("图标名称为空。"); }
            finally { Marshal.FreeCoTaskMem(text); }
        }

        public void Dispose()
        {
            if (folder != IntPtr.Zero) { Marshal.Release(folder); folder = IntPtr.Zero; }
            Release(shellView); shellView = null;
            Release(browser); browser = null;
            Release(dispatch); dispatch = null;
            Release(shellWindows); shellWindows = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    private delegate bool EnumMonitorProc(IntPtr monitor, IntPtr hdc, ref Rect bounds, IntPtr data);
    private delegate bool EnumChildProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, EnumMonitorProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int length);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint extendedStyle, string className, string windowName,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("shell32.dll")]
    private static extern int SHCreateItemWithParent(IntPtr parentId, IntPtr parentFolder, IntPtr childId, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item([MarshalAs(UnmanagedType.Struct)] object index, [MarshalAs(UnmanagedType.IDispatch)] out object item);
        [PreserveSig] int NewEnum(out IntPtr enumerator);
        [PreserveSig] int Register(IntPtr dispatch, int hwnd, int shellClass, out int cookie);
        [PreserveSig] int RegisterPending(int thread, ref object location, ref object root, int shellClass, out int cookie);
        [PreserveSig] int Revoke(int cookie);
        [PreserveSig] int OnNavigate(int cookie, ref object location);
        [PreserveSig] int OnActivated(int cookie, [MarshalAs(UnmanagedType.VariantBool)] bool active);
        [PreserveSig] int FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object location,
            [In, MarshalAs(UnmanagedType.Struct)] ref object root, int shellClass, out int hwnd, int options,
            [MarshalAs(UnmanagedType.IDispatch)] out object dispatch);
    }
    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, out IntPtr result);
    }
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
        [PreserveSig] int InsertMenusSB(IntPtr menu, IntPtr widths);
        [PreserveSig] int SetMenuSB(IntPtr menu, IntPtr holeMenu, IntPtr active);
        [PreserveSig] int RemoveMenusSB(IntPtr menu);
        [PreserveSig] int SetStatusTextSB(IntPtr text);
        [PreserveSig] int EnableModelessSB(int enable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr message, ushort id);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr hwnd);
        [PreserveSig] int SendControlMsg(uint id, uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object view);
    }
    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellViewWindow
    {
        [PreserveSig] int GetWindow(out IntPtr hwnd);
        [PreserveSig] int ContextSensitiveHelp(int enter);
    }
    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        [PreserveSig] int GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint type, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IntPtr other, uint hint, out int order);
    }
    // Flattened base and derived interface preserves all SDK vtable slots. Unused slots are never called.
    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView2
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        [PreserveSig] int GetFolder(ref Guid iid, out IntPtr folder);
        [PreserveSig] int Item(int index, out IntPtr pidl);
        [PreserveSig] int ItemCount(uint flags, out int count);
        [PreserveSig] int Items(uint flags, ref Guid iid, out IntPtr items);
        [PreserveSig] int GetSelectionMarkedItem(out int index);
        [PreserveSig] int GetFocusedItem(out int index);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out Point point);
        [PreserveSig] int GetSpacing(ref Point point);
        [PreserveSig] int GetDefaultSpacing(out Point point);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int index, uint flags);
        [PreserveSig] int SelectAndPositionItems(uint count,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] Point[] positions, uint flags);
        [PreserveSig] int SetGroupBy(IntPtr key, int ascending);
        [PreserveSig] int GetGroupBy(IntPtr key, IntPtr ascending);
        [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
        [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
        [PreserveSig] int SetTileViewProperties(IntPtr pidl, IntPtr properties);
        [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, IntPtr properties);
        [PreserveSig] int SetText(uint type, IntPtr text);
        [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
        [PreserveSig] int GetCurrentFolderFlags(out uint flags);
        [PreserveSig] int GetSortColumnCount(out int count);
        [PreserveSig] int SetSortColumns(IntPtr columns, int count);
        [PreserveSig] int GetSortColumns(IntPtr columns, int count);
        [PreserveSig] int GetItem(int index, ref Guid iid, out IntPtr item);
        [PreserveSig] int GetVisibleItem(int start, int previous, out int index);
        [PreserveSig] int GetSelectedItem(int start, out int index);
        [PreserveSig] int GetSelection(int noneImpliesFolder, out IntPtr selection);
        [PreserveSig] int GetSelectionState(IntPtr pidl, out uint flags);
        [PreserveSig] int InvokeVerbOnSelection(IntPtr verb);
        [PreserveSig] int SetViewModeAndIconSize(uint mode, int size);
        [PreserveSig] int GetViewModeAndIconSize(out uint mode, out int size);
    }
}
