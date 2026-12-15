using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopLayoutVault;

public sealed class SavedLayout
{
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string Kind { get; set; } = "manual";
    public string? Notes { get; set; }
    public DesktopSnapshot Snapshot { get; set; } = new(new(), new(), 32, 0);
}

public sealed class StoreSettings
{
    public bool AutoBackup { get; set; } = true;
    public bool AutoRestore { get; set; }
    public Dictionary<string, string> PreferredLayouts { get; set; } = new(StringComparer.Ordinal);
    public WindowRescueSettings WindowRescue { get; set; } = new();
    public WindowPositionGuardSettings WindowPositionGuard { get; set; } = new();
}

/// <summary>Independent, atomic JSON snapshots; saved layouts never share files with Explorer's cache.</summary>
public sealed class LayoutStore
{
    private const long MaxFileBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        MaxDepth = 32
    };
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        "manual", "automatic", "before-restore", "initial", "historical-candidate"
    };
    private readonly string layoutsPath;
    private readonly object activityLogGate = new();
    private readonly object layoutsGate = new();
    private readonly object warningsGate = new();
    public string RootPath { get; }
    public List<string> Warnings { get; } = new();
    internal BackgroundAtomicWriter AsyncWriter { get; } = new();

    public IReadOnlyList<string> GetWarningsSnapshot()
    {
        lock (warningsGate) return Warnings.ToArray();
    }

    internal bool FlushAsyncWrites(TimeSpan timeout) => AsyncWriter.FlushAll(timeout);

    public LayoutStore()
    {
        string? configured = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        RootPath = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopLayoutVault")
            : Environment.ExpandEnvironmentVariables(configured));
        layoutsPath = Path.Combine(RootPath, "layouts");
        Directory.CreateDirectory(layoutsPath);
    }

    public IReadOnlyList<SavedLayout> LoadAll()
    {
        lock (layoutsGate)
        {
            var result = new List<SavedLayout>();
            foreach (string path in Directory.EnumerateFiles(layoutsPath, "*.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    SavedLayout layout = ReadLayout(path, allowFutureTimestamp: true);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileNameWithoutExtension(path), layout.Id))
                        throw new InvalidDataException("文件名与布局 ID 不一致。");
                    if (layout.CreatedAt > DateTimeOffset.UtcNow.AddDays(2))
                        Warn($"布局“{layout.Name}”的保存时间晚于当前系统时钟（可能发生时钟回拨），已保留并加载。");
                    result.Add(layout);
                }
                catch (FileNotFoundException)
                {
                    // File was pruned concurrently; ignore without warning.
                }
                catch (Exception exception) when (IsDataOrFileError(exception))
                {
                    Warn($"布局文件 {Path.GetFileName(path)} 无法读取，原文件已保留：{exception.Message}");
                }
            }
            return result.OrderByDescending(layout => layout.CreatedAt).ToList();
        }
    }

    public SavedLayout Save(string name, DesktopSnapshot snapshot, string kind = "manual", string? notes = null)
    {
        var layout = new SavedLayout
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = NormalizeName(name),
            CreatedAt = DateTimeOffset.UtcNow,
            Kind = kind,
            Notes = notes,
            Snapshot = snapshot
        };
        Validate(layout);
        lock (layoutsGate)
        {
            AtomicWrite(LayoutPath(layout.Id), layout);
            if (kind == "automatic") PruneAutomaticSnapshots();
            else if (kind == "before-restore") PruneBeforeRestoreSnapshots();
        }
        return layout;
    }

    public void Delete(string id)
    {
        // Validate before forming the path: imported IDs never become arbitrary filesystem paths.
        lock (layoutsGate) File.Delete(LayoutPath(id));
    }

    public void Rename(string id, string name)
    {
        lock (layoutsGate)
        {
            string path = LayoutPath(id);
            SavedLayout layout = ReadLayout(path, allowFutureTimestamp: true);
            if (!StringComparer.OrdinalIgnoreCase.Equals(layout.Id, id))
                throw new InvalidDataException("文件名与布局 ID 不一致。");
            layout.Name = NormalizeName(name);
            Validate(layout, allowFutureTimestamp: true);
            AtomicWrite(path, layout);
        }
    }

    public void Export(SavedLayout layout, string path)
    {
        Validate(layout, allowFutureTimestamp: true);
        string destination = Path.GetFullPath(path);
        // Export is a copy, never an edit to the store, even if a caller supplies an internal path.
        string relative = Path.GetRelativePath(RootPath, destination);
        if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative))
            throw new InvalidOperationException("请选择备份目录以外的位置导出，避免覆盖已有备份。");
        AtomicWrite(destination, layout);
    }

    public SavedLayout Import(string path)
    {
        SavedLayout imported = ReadLayout(Path.GetFullPath(path));
        // Keep original capture time, but allocate an independent identity; import cannot replace a saved layout.
        imported.Id = Guid.NewGuid().ToString("N");
        // A recovered cache must remain visibly uncertain after export/import.
        imported.Kind = imported.Kind == "historical-candidate" ? "historical-candidate" : "manual";
        Validate(imported);
        lock (layoutsGate) AtomicWrite(LayoutPath(imported.Id), imported);
        return imported;
    }

    public StoreSettings LoadSettings()
    {
        string path = Path.Combine(RootPath, "settings.json");
        if (!File.Exists(path)) return new StoreSettings();
        try
        {
            StoreSettings settings = ReadJson<StoreSettings>(path, 1024 * 1024);
            ValidateCoreSettings(settings);
            try
            {
                settings.WindowRescue ??= new WindowRescueSettings();
                settings.WindowRescue.EnsureDefaultsIfNull();
                ValidateWindowRescueSettings(settings.WindowRescue);
            }
            catch (InvalidDataException rescueError)
            {
                Warn($"异常窗口恢复配置无效，已重置该部分为默认值（桌面布局设置已保留）：{rescueError.Message}");
                settings.WindowRescue = new WindowRescueSettings();
            }
            try
            {
                settings.WindowPositionGuard ??= new WindowPositionGuardSettings();
                ValidateWindowPositionGuardSettings(settings.WindowPositionGuard);
            }
            catch (InvalidDataException guardError)
            {
                Warn($"窗口防漂移配置无效，已重置该部分为默认值（其余设置已保留）：{guardError.Message}");
                settings.WindowPositionGuard = new WindowPositionGuardSettings();
            }
            return settings;
        }
        catch (Exception exception) when (IsDataOrFileError(exception))
        {
            Warn($"设置无法读取，已使用默认设置；原文件已保留：{exception.Message}");
            return new StoreSettings();
        }
    }

    public void SaveSettings(StoreSettings settings)
    {
        ValidateSettings(settings);
        AtomicWrite(Path.Combine(RootPath, "settings.json"), settings);
    }

    public static string TopologyKey(IReadOnlyList<MonitorState> monitors)
    {
        ValidateMonitors(monitors);
        // A display's Windows device index can change after docking; geometry, scale and primary status determine placement.
        string topology = string.Join(";", monitors
            .OrderBy(monitor => monitor.X).ThenBy(monitor => monitor.Y)
            .ThenBy(monitor => monitor.Width).ThenBy(monitor => monitor.Height)
            .ThenBy(monitor => monitor.Primary)
            .ThenBy(monitor => monitor.Dpi)
            .Select(monitor => FormattableString.Invariant($"{monitor.X},{monitor.Y},{monitor.Width},{monitor.Height},{(monitor.Primary ? 1 : 0)},{monitor.Dpi}")));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(topology))).ToLowerInvariant();
    }

    public void AppendActivityLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        lock (activityLogGate)
        {
            try
            {
                Directory.CreateDirectory(RootPath);
                string logPath = Path.Combine(RootPath, "activity.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length >= 2L * 1024 * 1024)
                {
                    string rotated = Path.Combine(RootPath, "activity.log.1");
                    File.Move(logPath, rotated, overwrite: true);
                }
                string line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
                File.AppendAllText(logPath, line, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static void AtomicWriteText(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        AtomicWriteBytes(path, new UTF8Encoding(false).GetBytes(text));
    }

    internal static void AtomicWriteBytes(string path, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (directory is null || !Directory.Exists(directory))
            throw new DirectoryNotFoundException("保存目录不存在。");
        string temporary = Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temporary, fullPath, overwrite: true);
                    break;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 4)
                {
                    Thread.Sleep(40 * (attempt + 1));
                }
            }
        }
        finally
        {
            // A failed write must leave the previous valid file intact.
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private string LayoutPath(string id)
    {
        ValidateId(id);
        return Path.Combine(layoutsPath, id + ".json");
    }

    private static SavedLayout ReadLayout(string path, bool allowFutureTimestamp = false)
    {
        SavedLayout layout = ReadJson<SavedLayout>(path, MaxFileBytes);
        Validate(layout, allowFutureTimestamp);
        return layout;
    }

    private static T ReadJson<T>(string path, long maxBytes) where T : class
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maxBytes) throw new InvalidDataException("文件超过允许的大小。");
        return JsonSerializer.Deserialize<T>(stream, JsonOptions)
            ?? throw new InvalidDataException("文件内容为空。");
    }

    private static void AtomicWrite<T>(string path, T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        if (bytes.LongLength > MaxFileBytes) throw new InvalidDataException("备份内容超过 16 MB，无法保存。");
        AtomicWriteBytes(path, bytes);
    }

    private static void Validate(SavedLayout layout, bool allowFutureTimestamp = false)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (layout.FormatVersion != 1) throw new InvalidDataException("不支持此备份格式版本。");
        ValidateId(layout.Id);
        if (layout.Name != NormalizeName(layout.Name)) throw new InvalidDataException("布局名称无效。");
        if (layout.CreatedAt < DateTimeOffset.UnixEpoch
            || (!allowFutureTimestamp && layout.CreatedAt > DateTimeOffset.UtcNow.AddDays(2)))
            throw new InvalidDataException("布局保存时间无效。");
        if (layout.Kind is null || !Kinds.Contains(layout.Kind)) throw new InvalidDataException("布局类型无效。");
        if (layout.Notes is { } notes && (notes.Length > 2000 || notes.Contains('\0')))
            throw new InvalidDataException("布局来源说明无效或超过 2000 个字符。");
        DesktopSnapshot snapshot = layout.Snapshot ?? throw new InvalidDataException("缺少图标布局。");
        ValidateMonitors(snapshot.Monitors);
        if (snapshot.IconSize is < 8 or > 1024) throw new InvalidDataException("图标大小无效。");
        bool spacingUnknown = snapshot.GridSpacingX == 0 && snapshot.GridSpacingY == 0;
        if (!spacingUnknown && (snapshot.GridSpacingX is < 8 or > 4096 || snapshot.GridSpacingY is < 8 or > 4096))
            throw new InvalidDataException("图标网格间距无效：必须同时未知，或两个方向均为 8–4096 像素。");
        if (snapshot.Icons is null || snapshot.Icons.Count > 20000)
            throw new InvalidDataException("图标数量无效。");
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DesktopIcon? icon in snapshot.Icons)
        {
            if (icon is null || string.IsNullOrWhiteSpace(icon.Id) || icon.Id.Length > 32768
                || icon.Name is null || icon.Name.Length > 8192 || icon.Id.Contains('\0') || icon.Name.Contains('\0'))
                throw new InvalidDataException("图标标识或名称无效。");
            if (!identities.Add(icon.Id)) throw new InvalidDataException("备份包含重复的图标标识。");
            if (icon.X is < -1000000 or > 1000000 || icon.Y is < -1000000 or > 1000000)
                throw new InvalidDataException("图标坐标超出允许范围。");
        }
    }

    private static void ValidateMonitors(IReadOnlyList<MonitorState>? monitors)
    {
        if (monitors is null || monitors.Count is < 1 or > 16)
            throw new InvalidDataException("显示器数量无效。");
        int primaries = 0;
        var rectangles = new HashSet<string>(StringComparer.Ordinal);
        foreach (MonitorState? monitor in monitors)
        {
            if (monitor is null || monitor.Device is null || monitor.Device.Length > 1024
                || monitor.Width is < 1 or > 131072 || monitor.Height is < 1 or > 131072
                || monitor.Dpi is < 48 or > 960
                || monitor.X is < -1000000 or > 1000000 || monitor.Y is < -1000000 or > 1000000)
                throw new InvalidDataException("显示器坐标或分辨率无效。");
            if (monitor.HasWorkArea)
            {
                if (monitor.WorkX < monitor.X || monitor.WorkY < monitor.Y
                    || (long)monitor.WorkX + monitor.WorkWidth > (long)monitor.X + monitor.Width
                    || (long)monitor.WorkY + monitor.WorkHeight > (long)monitor.Y + monitor.Height)
                    throw new InvalidDataException("显示器工作区超出显示器边界。");
            }
            else if (monitor.WorkWidth < 0 || monitor.WorkHeight < 0 || (monitor.WorkWidth == 0) != (monitor.WorkHeight == 0))
            {
                throw new InvalidDataException("显示器工作区尺寸无效。");
            }
            if (monitor.Primary) primaries++;
            string rectangle = FormattableString.Invariant($"{monitor.X},{monitor.Y},{monitor.Width},{monitor.Height}");
            if (!rectangles.Add(rectangle)) throw new InvalidDataException("备份包含重复的显示器边界。");
        }
        if (primaries != 1) throw new InvalidDataException("备份必须包含一个主显示器。");
    }

    private static void ValidateCoreSettings(StoreSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.PreferredLayouts is null || settings.PreferredLayouts.Count > 100)
            throw new InvalidDataException("显示器首选布局设置无效。");
        foreach (KeyValuePair<string, string> preference in settings.PreferredLayouts)
        {
            if (preference.Key.Length != 64 || preference.Key.Any(character => !Uri.IsHexDigit(character)))
                throw new InvalidDataException("首选布局的显示器标识无效。");
            ValidateId(preference.Value);
        }
    }

    private static void ValidateSettings(StoreSettings settings)
    {
        ValidateCoreSettings(settings);
        settings.WindowRescue ??= new WindowRescueSettings();
        settings.WindowRescue.EnsureDefaultsIfNull();
        ValidateWindowRescueSettings(settings.WindowRescue);
        settings.WindowPositionGuard ??= new WindowPositionGuardSettings();
        ValidateWindowPositionGuardSettings(settings.WindowPositionGuard);
    }

    private static void ValidateWindowPositionGuardSettings(WindowPositionGuardSettings guard)
    {
        if (guard.DriftThresholdPx is < WindowPositionGuardSettings.MinDriftThresholdPx or > WindowPositionGuardSettings.MaxDriftThresholdPx)
            throw new InvalidDataException($"漂移触发阈值必须在 {WindowPositionGuardSettings.MinDriftThresholdPx}–{WindowPositionGuardSettings.MaxDriftThresholdPx} 像素之间。");
    }

    private static void ValidateWindowRescueSettings(WindowRescueSettings rescue)
    {
        if (!WindowHotkey.TryParse(rescue.Hotkey, out WindowHotkey parsed, out string? error))
            throw new InvalidDataException(error ?? "异常窗口恢复快捷键无效。");
        rescue.Hotkey = parsed.Normalized;
        ValidateStringList(rescue.IgnoredProcesses, "忽略进程名单");
        ValidateStringList(rescue.IgnoredClasses, "忽略类名名单");
        ValidateStringList(rescue.FlatBarProcesses, "扁条修复进程名单");
    }

    private static void ValidateStringList(List<string> list, string label)
    {
        if (list.Count > 200)
            throw new InvalidDataException($"{label}超过 200 项上限。");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduplicated = new List<string>(list.Count);
        for (int i = 0; i < list.Count; i++)
        {
            string trimmed = list[i]?.Trim() ?? "";
            if (trimmed.Length is < 1 or > 128 || trimmed.Any(char.IsControl))
                throw new InvalidDataException($"{label}包含无效项（长度需在 1–128 字符之间且不含控制字符）。");
            if (seen.Add(trimmed)) deduplicated.Add(trimmed);
        }
        list.Clear();
        list.AddRange(deduplicated);
    }

    private static string NormalizeName(string? name)
    {
        string trimmed = name?.Trim() ?? "";
        if (trimmed.Length is < 1 or > 120 || trimmed.Any(char.IsControl))
            throw new InvalidDataException("请输入 1–120 个字符的布局名称，且不要包含换行或控制字符。");
        return trimmed;
    }

    private static void ValidateId(string? id)
    {
        if (id is null || id.Length != 32 || !Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException("布局 ID 无效。");
    }

    private void PruneAutomaticSnapshots()
    {
        var protectedIds = LoadProtectedLayoutIds();
        foreach (SavedLayout obsolete in LoadAll()
            .Where(layout => layout.Kind == "automatic" && !protectedIds.Contains(layout.Id))
            .Skip(30))
        {
            try { File.Delete(LayoutPath(obsolete.Id)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Warn($"旧自动备份暂时无法清理，文件已保留：{exception.Message}");
            }
        }
    }

    private void PruneBeforeRestoreSnapshots()
    {
        var protectedIds = LoadProtectedLayoutIds();
        foreach (SavedLayout obsolete in LoadAll()
            .Where(layout => layout.Kind == "before-restore" && !protectedIds.Contains(layout.Id))
            .Skip(40))
        {
            try { File.Delete(LayoutPath(obsolete.Id)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Warn($"旧恢复前备份暂时无法清理，文件已保留：{exception.Message}");
            }
        }
    }

    private HashSet<string> LoadProtectedLayoutIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string settingsPath = Path.Combine(RootPath, "settings.json");
        if (File.Exists(settingsPath))
        {
            try
            {
                StoreSettings settings = ReadJson<StoreSettings>(settingsPath, 1024 * 1024);
                ValidateCoreSettings(settings);
                foreach (string preferredId in settings.PreferredLayouts.Values) ids.Add(preferredId);
            }
            catch (Exception exception) when (IsDataOrFileError(exception)) { }
        }
        string opsRoot = Path.Combine(RootPath, "collection-operations");
        if (Directory.Exists(opsRoot))
        {
            var terminalStages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "prepared", "completed", "undone", "rolled-back", "acknowledged"
            };
            foreach (string directory in Directory.EnumerateDirectories(opsRoot))
            {
                try
                {
                    string file = Path.Combine(directory, "operation.json");
                    if (!File.Exists(file) || new FileInfo(file).Length > 32L * 1024 * 1024) continue;
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 48 });
                    if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                    string? stage = document.RootElement.TryGetProperty("stage", out var stageEl) && stageEl.ValueKind == JsonValueKind.String
                        ? stageEl.GetString() : null;
                    if (stage is not null && terminalStages.Contains(stage)) continue;
                    if (document.RootElement.TryGetProperty("beforeLayoutId", out var beforeEl) && beforeEl.ValueKind == JsonValueKind.String)
                    {
                        string? beforeId = beforeEl.GetString();
                        if (!string.IsNullOrWhiteSpace(beforeId)) ids.Add(beforeId);
                    }
                }
                catch (Exception exception) when (IsDataOrFileError(exception)) { }
            }
        }
        return ids;
    }

    private void Warn(string warning)
    {
        lock (warningsGate)
        {
            if (!Warnings.Contains(warning, StringComparer.Ordinal)) Warnings.Add(warning);
        }
    }

    private static bool IsDataOrFileError(Exception exception) =>
        exception is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;
}

/// <summary>
/// Per-path serialized background atomic file writer that coalesces burst updates to the latest payload
/// and supports deterministic synchronous flushing on shutdown.
/// </summary>
internal sealed class BackgroundAtomicWriter
{
    private sealed class PathLane
    {
        public readonly object Gate = new();
        public byte[]? PendingBytes;
        public Action<Exception>? PendingOnError;
        public bool Running;
        public int WriteCount;
        public readonly ManualResetEventSlim IdleEvent = new(initialState: true);
    }

    private readonly ConcurrentDictionary<string, PathLane> lanes = new(StringComparer.OrdinalIgnoreCase);

    public void EnqueueText(string path, string text, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        EnqueueBytes(path, new UTF8Encoding(false).GetBytes(text), onError);
    }

    public void EnqueueBytes(string path, byte[] bytes, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string fullPath = Path.GetFullPath(path);
        PathLane lane = lanes.GetOrAdd(fullPath, _ => new PathLane());
        bool startWorker = false;
        lock (lane.Gate)
        {
            lane.PendingBytes = bytes;
            lane.PendingOnError = onError;
            if (!lane.Running)
            {
                lane.Running = true;
                lane.IdleEvent.Reset();
                startWorker = true;
            }
        }

        if (startWorker)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => DrainLane(fullPath, lane), null);
        }
    }

    public bool FlushAll(TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + Math.Max(0L, (long)timeout.TotalMilliseconds);
        while (true)
        {
            bool observedBusy = false;
            foreach (PathLane lane in lanes.Values)
            {
                if (!lane.IdleEvent.IsSet)
                {
                    observedBusy = true;
                    int remaining = (int)Math.Max(0L, deadline - Environment.TickCount64);
                    if (!lane.IdleEvent.Wait(remaining))
                        return false;
                }
            }
            if (!observedBusy)
                return true;
            if (Environment.TickCount64 >= deadline)
                return lanes.Values.All(l => l.IdleEvent.IsSet);
        }
    }

    internal int GetCompletedWriteCount(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return lanes.TryGetValue(fullPath, out PathLane? lane) ? Volatile.Read(ref lane.WriteCount) : 0;
    }

    private static void DrainLane(string fullPath, PathLane lane)
    {
        while (true)
        {
            byte[]? payload;
            Action<Exception>? onError;
            lock (lane.Gate)
            {
                payload = lane.PendingBytes;
                onError = lane.PendingOnError;
                lane.PendingBytes = null;
                lane.PendingOnError = null;
                if (payload is null)
                {
                    lane.Running = false;
                    lane.IdleEvent.Set();
                    return;
                }
            }

            try
            {
                LayoutStore.AtomicWriteBytes(fullPath, payload);
                Interlocked.Increment(ref lane.WriteCount);
            }
            catch (Exception ex)
            {
                try { onError?.Invoke(ex); } catch { }
            }
        }
    }
}
