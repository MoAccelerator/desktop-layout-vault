using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopLayoutVault;

public interface ICollectionDesktop
{
    DesktopSnapshot Capture();
    RestoreResult Restore(DesktopSnapshot snapshot, bool verifyOnly, bool skipOffscreen = false);
    (int X, int Y) GetGridSpacing();
    IReadOnlyList<Rectangle> GetWorkingAreas();
}

public sealed record CollectionIssue(string Id, string Name, string Reason);

public sealed record PendingCollectionOperation(
    string Id, string SourceName, string Stage, DateTimeOffset CreatedAt,
    string FolderPath, string OperationDirectory, int MoveCount, string? Error);

public sealed record UndoSummary(
    string Id, string SourceName, DateTimeOffset CompletedAt,
    string FolderPath, string OperationDirectory, int MoveCount, int AffectedIconCount);

public sealed class CollectionMove
{
    public string Source { get; set; } = "";
    public string Destination { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public bool IsDirectory { get; set; }
    public bool Moved { get; set; }
}

public sealed class CollectionPlan
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceName { get; set; } = "";
    [JsonIgnore]
    public string? SourcePresetJson { get; set; }
    public string DesktopRoot { get; set; } = "";
    public string FolderPath { get; set; } = "";
    public string OperationDirectory { get; set; } = "";
    public string Stage { get; set; } = "prepared";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DesktopSnapshot Before { get; set; } = new(new(), new(), 48, 0);
    public List<DesktopIcon> VisibleTargets { get; set; } = new();
    public List<CollectionMove> Moves { get; set; } = new();
    public List<CollectionIssue> MissingIcons { get; set; } = new();
    public List<CollectionIssue> SkippedIcons { get; set; } = new();
    public string? BeforeLayoutId { get; set; }
    public string? SavedLayoutId { get; set; }
    public string? PendingSource { get; set; }
    public string? Error { get; set; }
}

public sealed record CollectionResult(int Positioned, int Collected, int Missing, int Skipped,
    string FolderPath, string OperationDirectory, string? SavedLayoutId, string Details);

/// <summary>
/// Moves only explicitly disconnected-preset items. The desktop abstraction permits isolated
/// integration tests: production calls use Shell COM; test calls use a temporary filesystem.
/// </summary>
public sealed class OffscreenCollectionEngine
{
    private const long MaxItemBytes = 2L * 1024 * 1024 * 1024;
    private const long MaxBatchBytes = 8L * 1024 * 1024 * 1024;
    private const int MaxRetainedTerminalOperations = 30;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        MaxDepth = 48
    };
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> TerminalOrPreparedStages = new(StringComparer.Ordinal)
    {
        "prepared", "completed", "undone", "rolled-back", "acknowledged"
    };
    private static readonly HashSet<string> PrunableStages = new(StringComparer.Ordinal)
    {
        "completed", "undone", "rolled-back", "acknowledged"
    };

    private readonly LayoutStore store;
    private readonly ICollectionDesktop desktop;
    private readonly string desktopRoot;
    private readonly string operationsRoot;

    private bool undoCacheValid;
    private UndoSummary? cachedUndoSummary;
    private string? cachedJournalPath;
    private DateTime cachedJournalWriteUtc;
    private long cachedJournalLength;
    private ulong cachedDirectorySignature;

    public OffscreenCollectionEngine(LayoutStore store, ICollectionDesktop? desktop = null, string? desktopRoot = null)
    {
        this.store = store;
        this.desktop = desktop ?? new WindowsCollectionDesktop();
        this.desktopRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            desktopRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)));
        operationsRoot = Path.Combine(store.RootPath, "collection-operations");
    }

    public bool CanUndo => GetLatestUndoSummary() is not null;

    public void InvalidateCache()
    {
        undoCacheValid = false;
        cachedUndoSummary = null;
        cachedJournalPath = null;
        cachedJournalWriteUtc = default;
        cachedJournalLength = -1;
        cachedDirectorySignature = 0;
    }

    public UndoSummary? GetLatestUndoSummary()
    {
        if (undoCacheValid && IsJournalStampCurrent())
            return cachedUndoSummary;

        var latest = InspectLatestOperation();
        if (latest is { Stage: "completed", Plan: { } plan })
        {
            try
            {
                ValidatePlan(plan);
                int affectedCount = plan.VisibleTargets.Select(i => i.Id)
                    .Concat(plan.Moves.Select(m => m.Source))
                    .Distinct(Paths).Count();
                cachedUndoSummary = new UndoSummary(
                    plan.Id,
                    plan.SourceName,
                    plan.CompletedAt ?? plan.CreatedAt,
                    plan.FolderPath,
                    plan.OperationDirectory,
                    plan.Moves.Count,
                    affectedCount);
            }
            catch (Exception e) when (IsHandledPlanError(e))
            {
                cachedUndoSummary = null;
            }
        }
        else
        {
            cachedUndoSummary = null;
        }

        RecordJournalStamp(latest?.JournalPath);
        undoCacheValid = true;
        return cachedUndoSummary;
    }

    public IReadOnlyList<PendingCollectionOperation> FindUnfinishedOperations()
    {
        if (!Directory.Exists(operationsRoot)) return Array.Empty<PendingCollectionOperation>();
        var result = new List<(DateTimeOffset SortKey, PendingCollectionOperation Operation)>();
        foreach (string directory in Directory.EnumerateDirectories(operationsRoot))
        {
            string folderId = Path.GetFileName(directory);
            if (!Guid.TryParseExact(folderId, "N", out _)) continue;
            string file = Path.Combine(directory, "operation.json");
            if (!File.Exists(file)) continue;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 32L * 1024 * 1024) continue;
                var plan = JsonSerializer.Deserialize<CollectionPlan>(File.ReadAllText(file), Json);
                if (plan is null || !Paths.Equals(plan.Id, folderId)) continue;
                if (string.IsNullOrWhiteSpace(plan.Stage) || TerminalOrPreparedStages.Contains(plan.Stage)) continue;
                DateTimeOffset sortKey = plan.UpdatedAt ?? plan.CompletedAt ?? plan.CreatedAt;
                result.Add((sortKey, new PendingCollectionOperation(
                    plan.Id,
                    string.IsNullOrWhiteSpace(plan.SourceName) ? plan.Id : plan.SourceName,
                    plan.Stage,
                    plan.CreatedAt,
                    plan.FolderPath ?? "",
                    Path.Combine(operationsRoot, plan.Id),
                    plan.Moves?.Count ?? 0,
                    plan.Error)));
            }
            catch (Exception e) when (IsHandledPlanError(e))
            {
                // Corrupt unfinished journal: surface it rather than silently hiding a broken state.
                var fallbackTime = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                result.Add((fallbackTime, new PendingCollectionOperation(
                    folderId,
                    folderId,
                    "corrupt-operation-journal",
                    fallbackTime,
                    "",
                    directory,
                    0,
                    e.Message)));
            }
        }
        return result
            .OrderByDescending(entry => entry.SortKey)
            .ThenByDescending(entry => entry.Operation.Id, StringComparer.Ordinal)
            .Select(entry => entry.Operation)
            .ToArray();
    }

    public void DismissUnfinishedOperation(string operationId)
    {
        string file = OperationJournalPath(operationId);
        if (!File.Exists(file)) throw new FileNotFoundException("找不到对应的收纳操作清单。", file);
        string opDirectory = Path.Combine(operationsRoot, operationId);
        CollectionPlan? plan = null;
        try { plan = JsonSerializer.Deserialize<CollectionPlan>(File.ReadAllText(file), Json); }
        catch (Exception e) when (IsHandledPlanError(e)) { }
        if (plan is not null && plan.Stage is "completed" or "undone" or "rolled-back")
            throw new InvalidOperationException("该收纳操作已完结，无需忽略。");
        if (plan is not null && plan.Stage == "acknowledged")
        {
            InvalidateCache();
            return;
        }
        if (plan is null)
        {
            string backupName = $"operation.corrupt-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}.json";
            string backupPath = Path.Combine(opDirectory, backupName);
            File.Copy(file, backupPath, overwrite: false);
            var originalCreated = Directory.Exists(opDirectory)
                ? new DateTimeOffset(Directory.GetCreationTimeUtc(opDirectory), TimeSpan.Zero)
                : DateTimeOffset.UtcNow;
            plan = new CollectionPlan
            {
                Id = operationId,
                SourceName = operationId,
                DesktopRoot = desktopRoot,
                OperationDirectory = opDirectory,
                CreatedAt = originalCreated,
                Error = $"损坏的操作清单已保留备份至 {backupName}，并由用户确认忽略。"
            };
        }
        plan.OperationDirectory = opDirectory;
        plan.Stage = "acknowledged";
        plan.PendingSource = null;
        plan.CompletedAt ??= DateTimeOffset.UtcNow;
        Save(plan);
        InvalidateCache();
    }

    public CollectionResult ResumeRollback(string operationId, bool restoreAllDesktopIcons = false)
    {
        string file = OperationJournalPath(operationId);
        if (!File.Exists(file)) throw new InvalidOperationException("找不到指定的未完成收纳记录。");
        var plan = JsonSerializer.Deserialize<CollectionPlan>(File.ReadAllText(file), Json)
            ?? throw new InvalidDataException("收纳操作清单为空。");
        ValidatePlan(plan);
        if (plan.Stage == "rolled-back")
            return Result(plan, 0, 0, plan.BeforeLayoutId, "该收纳操作此前已完成回滚，无需重复移动文件。");
        if (TerminalOrPreparedStages.Contains(plan.Stage))
            throw new InvalidOperationException($"操作当前处于“{plan.Stage}”状态，不属于需要续跑回滚的未完成记录。");

        InvalidateCache();
        try
        {
            var current = desktop.Capture();
            store.Save("续跑回滚前 · " + DateTime.Now.ToString("MM-dd HH:mm:ss"), current, "before-restore",
                "续跑未完成收纳回滚前的桌面状态：" + plan.OperationDirectory);
        }
        catch (Exception) { /* Best-effort snapshot before recovery; never block rollback itself. */ }

        plan.Stage = "rolling-back";
        TrySave(plan);
        var failures = new List<string>();
        int returnedCount = 0;
        foreach (var move in plan.Moves.AsEnumerable().Reverse())
        {
            try
            {
                bool sourceExists = Exists(move.Source);
                bool destinationExists = Exists(move.Destination);
                if (sourceExists && destinationExists)
                    throw new IOException("原路径和收纳路径同时存在，未覆盖任何一方：" + move.Source);
                if (destinationExists)
                {
                    if (Fingerprint(move.Destination, move.IsDirectory, out _) != move.Fingerprint)
                        throw new IOException("收纳内容已变化，未强行撤回：" + move.Destination);
                    plan.PendingSource = move.Source;
                    TrySave(plan);
                    Move(move.Destination, move.Source, move.IsDirectory);
                    move.Moved = false;
                    returnedCount++;
                    plan.PendingSource = null;
                    TrySave(plan);
                }
                else if (!sourceExists)
                {
                    throw new IOException("原路径和收纳路径均不存在：" + move.Source);
                }
                else
                {
                    bool wasMoved = move.Moved;
                    if (move.Moved)
                    {
                        move.Moved = false;
                        TrySave(plan);
                    }
                    if (wasMoved && Fingerprint(move.Source, move.IsDirectory, out _) != move.Fingerprint)
                        throw new IOException("原路径内容已变化，已保留当前内容但不能确认完整撤回：" + move.Source);
                }
            }
            catch (Exception e) { failures.Add(e.Message); }
        }

        try { RemoveEmptyOwnFolder(plan); }
        catch (Exception e) { failures.Add(e.Message); }

        int positionedCount = 0;
        try
        {
            var expectedSources = plan.Moves.Where(m => Exists(m.Source)).Select(m => m.Source).ToArray();
            bool folderRemoved = plan.FolderPath.Length > 0 && !Exists(plan.FolderPath);
            var restored = WaitFor(s =>
                expectedSources.All(src => s.Icons.Any(a => Paths.Equals(a.Id, src))) &&
                (!folderRemoved || !s.Icons.Any(a => Paths.Equals(a.Id, plan.FolderPath))));
            if (!NativeDesktop.TopologyMatches(restored.Monitors, plan.Before.Monitors))
                throw new InvalidOperationException("当前屏幕配置与操作前不一致，文件已移回桌面，原图标位置备份保留在布局列表中。");
            var affectedIds = plan.VisibleTargets.Select(i => i.Id).Concat(plan.Moves.Select(m => m.Source)).ToHashSet(Paths);
            var desiredBeforeIcons = restoreAllDesktopIcons
                ? plan.Before.Icons
                : plan.Before.Icons.Where(i => affectedIds.Contains(i.Id)).ToList();
            var existingIds = restored.Icons.Select(i => i.Id).ToHashSet(Paths);
            var targets = desiredBeforeIcons.Where(i => existingIds.Contains(i.Id)).ToList();
            if (targets.Count > 0)
            {
                var restoreResult = desktop.Restore(plan.Before with { Icons = targets }, verifyOnly: false, skipOffscreen: true);
                RequireRestored(restoreResult, targets.Count, requirePositions: true, allowSkipped: true);
                positionedCount = restoreResult.Moved;
            }
        }
        catch (Exception e) { failures.Add(e.Message); }

        plan.PendingSource = null;
        if (failures.Count == 0)
        {
            plan.Stage = "rolled-back";
            plan.CompletedAt = DateTimeOffset.UtcNow;
            plan.Error = null;
            TrySave(plan);
            InvalidateCache();
            string details = $"已完成未完结收纳的回滚恢复：移回 {returnedCount} 项，恢复 {positionedCount} 个在场图标位置。";
            return Result(plan, positionedCount, returnedCount, plan.BeforeLayoutId, details);
        }

        plan.Stage = "rollback-needs-attention";
        plan.Error = string.Join("\n", failures);
        TrySave(plan);
        InvalidateCache();
        throw new InvalidOperationException(
            "续跑回滚后仍有项目需要手动检查（清单：" + plan.OperationDirectory + "）：\n" + string.Join("\n", failures));
    }

    public CollectionPlan Prepare(string sourceName, DesktopSnapshot before,
        IReadOnlyList<DesktopIcon> visibleTargets, IReadOnlyList<DesktopIcon> offscreenIcons,
        string folderName, int? sourceIconSize = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(visibleTargets);
        ArgumentNullException.ThrowIfNull(offscreenIcons);
        if (string.IsNullOrWhiteSpace(sourceName) || sourceName.Length > 120)
            throw new InvalidDataException("预设名称无效。");
        if (sourceIconSize is > 0 && sourceIconSize != before.IconSize)
            throw new InvalidOperationException($"当前图标大小为 {before.IconSize}px，预设为 {sourceIconSize}px，请先调整为相同大小。");
        string normalizedFolder = folderName?.Trim() ?? "";
        ValidateName(normalizedFolder);
        var allIds = new HashSet<string>(Paths);
        foreach (var icon in visibleTargets.Concat(offscreenIcons))
            if (string.IsNullOrWhiteSpace(icon.Id) || !allIds.Add(icon.Id))
                throw new InvalidDataException("预设包含空白或重复的图标标识。");
        var beforeIds = before.Icons.ToDictionary(i => i.Id, Paths);
        var plan = new CollectionPlan
        {
            SourceName = sourceName,
            DesktopRoot = desktopRoot,
            Before = Copy(before)
        };
        plan.OperationDirectory = Path.Combine(operationsRoot, plan.Id);
        var occupiedTargets = new HashSet<(int X, int Y)>();
        foreach (var icon in visibleTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!NativeDesktop.IsWithinMonitorBounds(icon.X, icon.Y, before.Monitors, before.IconSize))
                throw new InvalidOperationException($"“{icon.Name}”的目标位置不在当前已连接屏幕内，请重新指定屏幕对应关系。");
            if (!occupiedTargets.Add((icon.X, icon.Y)))
                throw new InvalidDataException("预设中有两个图标的目标位置相同。");
            if (beforeIds.ContainsKey(icon.Id)) plan.VisibleTargets.Add(icon);
            else plan.MissingIcons.Add(new(icon.Id, icon.Name, "当前桌面没有此项目；可能已收纳、改名、移动或删除，本次不改动。"));
        }

        long totalBatchBytes = 0;
        foreach (var icon in offscreenIcons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!beforeIds.ContainsKey(icon.Id))
            {
                plan.MissingIcons.Add(new(icon.Id, icon.Name, "当前桌面没有此项目；可能已经收纳，本次不重复移动。"));
                continue;
            }
            try
            {
                if (!IsDirectChild(icon.Id, desktopRoot))
                    throw new InvalidOperationException("系统虚拟图标、公共桌面或其他路径不移入个人文件夹。");
                string fullSource = Path.GetFullPath(icon.Id);
                EnsureNotSelfDirectoryOrExecutable(fullSource);
                var attributes = File.GetAttributes(fullSource);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0)
                    throw new InvalidOperationException("系统项目或链接跳转保持原样。");
                bool directory = (attributes & FileAttributes.Directory) != 0;
                string fingerprint = Fingerprint(fullSource, directory, out long itemBytes, cancellationToken);
                if (checked(totalBatchBytes + itemBytes) > MaxBatchBytes)
                    throw new InvalidOperationException("单次收纳总大小超过8GB上限，请分批或手动处理此项目。");
                totalBatchBytes += itemBytes;
                plan.Moves.Add(new CollectionMove
                {
                    Source = fullSource,
                    IsDirectory = directory,
                    Fingerprint = fingerprint
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                plan.SkippedIcons.Add(new(icon.Id, icon.Name, e.Message));
            }
        }

        if (plan.Moves.Count > 0)
        {
            string candidate = Path.Combine(desktopRoot, normalizedFolder);
            int suffix = 2;
            while (Exists(candidate)) candidate = Path.Combine(desktopRoot, normalizedFolder + " (" + suffix++ + ")");
            plan.FolderPath = candidate;
            foreach (var move in plan.Moves) move.Destination = Path.Combine(candidate, Path.GetFileName(move.Source));
        }
        if (plan.VisibleTargets.Count == 0 && plan.Moves.Count == 0)
            throw new InvalidOperationException("没有可应用的位置或可收纳的桌面项目。缺失的图标和系统图标都保持原样。");
        cancellationToken.ThrowIfCancellationRequested();
        ValidatePlan(plan);
        CheckTargetCollisions(plan, before);
        if (plan.Moves.Count > 0) _ = FindFreeCell(before, plan);
        CheckNativePreflight(plan, before);
        return plan;
    }

    public CollectionResult Execute(CollectionPlan plan)
    {
        ValidatePlan(plan);
        if (plan.Stage != "prepared") throw new InvalidOperationException("这份操作计划已经执行过，请重新预览。");
        var before = desktop.Capture();
        if (!Equivalent(plan.Before, before))
            throw new InvalidOperationException("预览后桌面内容、位置或屏幕配置发生变化，请刷新预览后再操作。");
        CheckNativePreflight(plan, before);
        CheckTargetCollisions(plan, before);
        if (plan.Moves.Count > 0) _ = FindFreeCell(before, plan);
        long batchBytes = 0;
        foreach (var move in plan.Moves)
        {
            if (Exists(move.Destination) || Fingerprint(move.Source, move.IsDirectory, out long itemBytes) != move.Fingerprint)
                throw new IOException("待收纳项目发生变化或目标已存在，请刷新预览。本次未移动文件。");
            batchBytes = checked(batchBytes + itemBytes);
            if (batchBytes > MaxBatchBytes)
                throw new InvalidOperationException("待收纳项目总大小超过8GB上限，已取消操作。");
        }
        if (plan.Moves.Count > 0 && Exists(plan.FolderPath))
            throw new IOException("收纳文件夹已经存在，请刷新预览选择新的文件夹。");
        if (plan.SourcePresetJson is not null && Encoding.UTF8.GetByteCount(plan.SourcePresetJson) > 16 * 1024 * 1024)
            throw new InvalidDataException("原始预设超过16MB，无法保存操作备份。");

        InvalidateCache();
        Directory.CreateDirectory(plan.OperationDirectory);
        var undo = store.Save("收纳前 · " + DateTime.Now.ToString("MM-dd HH:mm:ss"), before, "before-restore",
            "收纳前完整状态；文件原路径与撤回清单见 " + plan.OperationDirectory);
        plan.BeforeLayoutId = undo.Id;
        Write(Path.Combine(plan.OperationDirectory, "before-layout.json"), undo);
        if (plan.SourcePresetJson is not null)
            WriteText(Path.Combine(plan.OperationDirectory, "source-preset.json"), plan.SourcePresetJson);
        plan.Stage = "moving";
        Save(plan);
        try
        {
            if (plan.Moves.Count > 0) Directory.CreateDirectory(plan.FolderPath);
            foreach (var move in plan.Moves)
            {
                plan.PendingSource = move.Source;
                Save(plan);
                Move(move.Source, move.Destination, move.IsDirectory);
                move.Moved = true;
                Save(plan);
                if (Exists(move.Source) || !Exists(move.Destination))
                    throw new IOException("收纳移动后目标不存在或源路径仍残留，将尝试撤回本次改动。");
            }
            plan.PendingSource = null;
            plan.Stage = "positioning";
            Save(plan);
            var settled = WaitFor(s =>
                plan.Moves.All(m => !s.Icons.Any(i => Paths.Equals(i.Id, m.Source))) &&
                (plan.Moves.Count == 0 || s.Icons.Any(i => Paths.Equals(i.Id, plan.FolderPath))));
            if (!NativeDesktop.TopologyMatches(before.Monitors, settled.Monitors))
                throw new InvalidOperationException("收纳期间屏幕配置发生变化，将尝试撤回。");

            // Place the newly created collection folder FIRST so it vacates any top-left auto-placed slot
            // before VisibleTargets move into their destination cells.
            var targets = new List<DesktopIcon>(plan.VisibleTargets.Count + 1);
            if (plan.Moves.Count > 0)
            {
                var folder = settled.Icons.Single(i => Paths.Equals(i.Id, plan.FolderPath));
                var point = FindFreeCell(settled, plan);
                targets.Add(folder with { X = point.X, Y = point.Y });
            }
            targets.AddRange(plan.VisibleTargets);

            var target = settled with { Icons = targets };
            if (targets.Count > 0) RequireRestored(desktop.Restore(target, false), targets.Count);
            Thread.Sleep(350);
            var final = desktop.Capture();
            VerifyTargets(final, targets, final.Monitors, final.IconSize);
            VerifyUntouched(plan, final);
            foreach (var move in plan.Moves)
                if (Exists(move.Source) || Fingerprint(move.Destination, move.IsDirectory, out _) != move.Fingerprint)
                    throw new IOException("收纳后独立文件核验失败。");

            var saved = store.Save("当前屏幕 · " + Short(plan.SourceName), final, "manual",
                "按已连接屏幕应用预设，其余指定项目收纳到 " + plan.FolderPath + "。撤回清单：" + plan.OperationDirectory);
            plan.SavedLayoutId = saved.Id;
            Write(Path.Combine(plan.OperationDirectory, "after-layout.json"), saved);
            plan.Stage = "completed";
            plan.CompletedAt = DateTimeOffset.UtcNow;
            Save(plan);
            PruneTerminalOperations();
            InvalidateCache();
            string details = $"已核验当前屏幕 {plan.VisibleTargets.Count} 个图标位置，收纳 {plan.Moves.Count} 项；缺失 {plan.MissingIcons.Count} 项，保持原样 {plan.SkippedIcons.Count} 项。";
            if (plan.Moves.Count > 0) details += "\n文件夹：" + plan.FolderPath;
            details += "\n完整操作前布局和文件原路径已保存，可使用“撤回最近一次收纳”。";
            return Result(plan, plan.VisibleTargets.Count, plan.Moves.Count, saved.Id, details);
        }
        catch (Exception error)
        {
            plan.PendingSource = null;
            plan.Error = error.ToString();
            var failures = RollbackAfterFailure(plan);
            plan.Stage = failures.Count == 0 ? "rolled-back" : "rollback-needs-attention";
            if (failures.Count == 0) plan.CompletedAt = DateTimeOffset.UtcNow;
            plan.Error += "\n" + string.Join("\n", failures);
            TrySave(plan);
            InvalidateCache();
            throw new InvalidOperationException(failures.Count == 0
                ? "操作未完成，本次文件移动和图标位置已撤回。原因：" + error.Message
                : "操作未完成，部分改动需要检查。完整清单保留在 " + plan.OperationDirectory + "。原因：" + error.Message, error);
        }
    }

    public CollectionResult UndoLatest(bool restoreAllDesktopIcons = false)
    {
        var plan = RequireUndoablePlan();
        ValidatePlan(plan);
        var current = desktop.Capture();
        if (!NativeDesktop.TopologyMatches(current.Monitors, plan.Before.Monitors) || current.IconSize != plan.Before.IconSize)
            throw new InvalidOperationException("请先恢复收纳时的屏幕配置和图标大小，再撤回收纳。");

        var affectedIds = plan.VisibleTargets.Select(i => i.Id).Concat(plan.Moves.Select(m => m.Source)).ToHashSet(Paths);
        var desiredBeforeIcons = restoreAllDesktopIcons
            ? plan.Before.Icons.ToList()
            : plan.Before.Icons.Where(i => affectedIds.Contains(i.Id)).ToList();

        // Preflight the real target coordinates BEFORE moving any files out of the collection folder.
        var currentIds = current.Icons.Select(i => i.Id).ToHashSet(Paths);
        var preflightTargets = desiredBeforeIcons.Where(i => currentIds.Contains(i.Id)).ToList();
        if (preflightTargets.Count > 0)
        {
            RequireRestored(
                desktop.Restore(plan.Before with { Icons = preflightTargets }, verifyOnly: true, skipOffscreen: true),
                preflightTargets.Count, requirePositions: false, allowSkipped: true);
        }
        else if (current.Icons.Count > 0)
        {
            var probe = current.Icons.Take(1).ToList();
            RequireRestored(
                desktop.Restore(current with { Icons = probe }, verifyOnly: true, skipOffscreen: true),
                probe.Count, requirePositions: false, allowSkipped: true);
        }
        VerifyUndoGridPreflight(current, desiredBeforeIcons);

        foreach (var move in plan.Moves)
        {
            if (Exists(move.Source)) throw new IOException("原路径已有同名项目，撤回不会覆盖。请先处理：" + move.Source);
            if (!Exists(move.Destination) || Fingerprint(move.Destination, move.IsDirectory, out _) != move.Fingerprint)
                throw new IOException("收纳项目缺失或已修改，撤回不会覆盖或猜测，请先检查：" + move.Destination);
        }
        CheckUndoCollisions(plan, current, desiredBeforeIcons);

        InvalidateCache();
        store.Save("撤回收纳前 · " + DateTime.Now.ToString("MM-dd HH:mm:ss"), current, "before-restore");
        plan.Stage = "undoing";
        Save(plan);
        var returned = new List<CollectionMove>();
        try
        {
            foreach (var move in plan.Moves.AsEnumerable().Reverse())
            {
                plan.PendingSource = move.Source;
                Save(plan);
                Move(move.Destination, move.Source, move.IsDirectory);
                returned.Add(move);
                move.Moved = false;
                Save(plan);
            }
            plan.PendingSource = null;
            var settled = WaitFor(s => plan.Moves.All(m => s.Icons.Any(i => Paths.Equals(i.Id, m.Source))));
            var existing = settled.Icons.Select(i => i.Id).ToHashSet(Paths);
            var targets = desiredBeforeIcons.Where(i => existing.Contains(i.Id)).ToList();
            int positionedCount = 0;
            if (targets.Count > 0)
            {
                var restoreResult = desktop.Restore(plan.Before with { Icons = targets }, verifyOnly: false, skipOffscreen: true);
                RequireRestored(restoreResult, targets.Count, requirePositions: true, allowSkipped: true);
                positionedCount = restoreResult.Moved;
            }
            foreach (var move in plan.Moves)
                if (Exists(move.Destination) || Fingerprint(move.Source, move.IsDirectory, out _) != move.Fingerprint)
                    throw new IOException("撤回后的文件核验失败。");
            RemoveEmptyOwnFolder(plan);
            var final = WaitFor(s => !s.Icons.Any(i => Paths.Equals(i.Id, plan.FolderPath)) || plan.FolderPath.Length == 0 || Exists(plan.FolderPath));
            VerifyTargets(final, targets, final.Monitors, final.IconSize);
            var saved = store.Save("已撤回收纳 · " + Short(plan.SourceName), final, "manual",
                "恢复了本次收纳文件原路径及目标图标的收纳前位置。原清单：" + plan.OperationDirectory);
            plan.Stage = "undone";
            plan.PendingSource = null;
            plan.CompletedAt = DateTimeOffset.UtcNow;
            plan.SavedLayoutId = saved.Id;
            Save(plan);
            PruneTerminalOperations();
            InvalidateCache();
            return Result(plan, positionedCount, returned.Count, saved.Id,
                $"已撤回 {returned.Count} 项收纳，并核验 {positionedCount} 个图标的位置。原路径出现同名文件时不会覆盖。");
        }
        catch (Exception e)
        {
            plan.PendingSource = null;
            var failures = new List<string>();
            if (returned.Count > 0)
            {
                try
                {
                    if (!Exists(plan.FolderPath)) Directory.CreateDirectory(plan.FolderPath);
                    EnsurePlainFolder(plan);
                }
                catch (Exception error) { failures.Add(error.Message); }
            }
            foreach (var move in returned.AsEnumerable().Reverse())
            {
                try
                {
                    if (!Exists(move.Source) || Exists(move.Destination))
                        throw new IOException("撤回失败后无法安全放回收纳文件夹：" + move.Source);
                    Move(move.Source, move.Destination, move.IsDirectory);
                    move.Moved = true;
                    TrySave(plan);
                }
                catch (Exception error) { failures.Add(error.Message); }
            }
            try
            {
                bool expectFolderIcon = plan.Moves.Count > 0 && Exists(plan.FolderPath);
                var settledBack = WaitFor(s =>
                    returned.All(m => s.Icons.All(i => !Paths.Equals(i.Id, m.Source))) &&
                    (!expectFolderIcon || s.Icons.Any(i => Paths.Equals(i.Id, plan.FolderPath))));
                var existingIds = settledBack.Icons.Select(i => i.Id).ToHashSet(Paths);
                var currentTargets = current.Icons.Where(i => existingIds.Contains(i.Id)).ToList();
                if (currentTargets.Count > 0)
                    RequireRestored(
                        desktop.Restore(current with { Icons = currentTargets }, verifyOnly: false, skipOffscreen: true),
                        currentTargets.Count, requirePositions: true, allowSkipped: true);
            }
            catch (Exception error) { failures.Add(error.Message); }
            plan.Stage = failures.Count == 0 ? "completed" : "undo-needs-attention";
            plan.Error = e + "\n" + string.Join("\n", failures);
            TrySave(plan);
            InvalidateCache();
            throw new InvalidOperationException(
                "撤回未完成。" + (failures.Count == 0 ? "文件已放回收纳文件夹，可处理原因后重试。" : "请检查操作清单：" + plan.OperationDirectory) + " 原因：" + e.Message, e);
        }
    }

    private List<string> RollbackAfterFailure(CollectionPlan plan)
    {
        var failures = new List<string>();
        plan.Stage = "rolling-back";
        TrySave(plan);
        foreach (var move in plan.Moves.AsEnumerable().Reverse())
        {
            try
            {
                bool source = Exists(move.Source), destination = Exists(move.Destination);
                if (source && destination) throw new IOException("原路径和收纳路径同时存在，未覆盖任何一方：" + move.Source);
                if (destination)
                {
                    if (Fingerprint(move.Destination, move.IsDirectory, out _) != move.Fingerprint)
                        throw new IOException("收纳内容已变化，未强行撤回：" + move.Destination);
                    Move(move.Destination, move.Source, move.IsDirectory);
                    move.Moved = false;
                    TrySave(plan);
                }
                else if (!source) throw new IOException("原路径和收纳路径均不存在：" + move.Source);
                else if (move.Moved && Fingerprint(move.Source, move.IsDirectory, out _) != move.Fingerprint)
                    throw new IOException("原路径内容已变化，已保留当前内容但不能确认完整撤回：" + move.Source);
            }
            catch (Exception e) { failures.Add(e.Message); }
        }
        try { RemoveEmptyOwnFolder(plan); } catch (Exception e) { failures.Add(e.Message); }
        try
        {
            var expectedSources = plan.Moves.Where(m => Exists(m.Source)).Select(m => m.Source).ToArray();
            bool folderRemoved = plan.FolderPath.Length > 0 && !Exists(plan.FolderPath);
            var restored = WaitFor(s =>
                expectedSources.All(src => s.Icons.Any(a => Paths.Equals(a.Id, src))) &&
                (!folderRemoved || !s.Icons.Any(a => Paths.Equals(a.Id, plan.FolderPath))));
            if (!NativeDesktop.TopologyMatches(restored.Monitors, plan.Before.Monitors))
                throw new InvalidOperationException("屏幕配置变化，已保留图标位置备份。");
            var existingIds = restored.Icons.Select(i => i.Id).ToHashSet(Paths);
            var beforeTargets = plan.Before.Icons.Where(i => existingIds.Contains(i.Id)).ToList();
            if (beforeTargets.Count > 0)
                RequireRestored(
                    desktop.Restore(plan.Before with { Icons = beforeTargets }, verifyOnly: false, skipOffscreen: true),
                    beforeTargets.Count, requirePositions: true, allowSkipped: true);
        }
        catch (Exception e) { failures.Add(e.Message); }
        return failures;
    }

    private (int X, int Y) FindFreeCell(DesktopSnapshot current, CollectionPlan plan)
    {
        var spacing = desktop.GetGridSpacing();
        if (spacing.X <= 0 || spacing.Y <= 0) throw new InvalidOperationException("图标网格间距无效。");
        var targetIds = plan.VisibleTargets.Select(i => i.Id).ToHashSet(Paths);
        var movingSources = plan.Moves.Select(m => m.Source).ToHashSet(Paths);
        var occupied = plan.VisibleTargets
            .Concat(current.Icons.Where(i => !targetIds.Contains(i.Id) && !movingSources.Contains(i.Id) && !Paths.Equals(i.Id, plan.FolderPath)))
            .ToArray();
        var radius = CollisionRadius(current, spacing);
        var workAreas = desktop.GetWorkingAreas()
            .OrderByDescending(area => plan.VisibleTargets.Any(t => area.Contains(t.X, t.Y)))
            .ToArray();
        foreach (var work in workAreas)
        {
            if (work.Width <= 0 || work.Height <= 0) continue;
            var samples = current.Icons
                .Where(i => work.Contains(i.X, i.Y) && !movingSources.Contains(i.Id) && !Paths.Equals(i.Id, plan.FolderPath))
                .ToArray();
            if (samples.Length == 0) samples = plan.Before.Icons.Where(i => work.Contains(i.X, i.Y)).ToArray();
            var sample = samples
                .GroupBy(i => (X: Mod(i.X - work.X, spacing.X), Y: Mod(i.Y - work.Y, spacing.Y)))
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();
            if (sample is null) continue; // Do not guess the alignment of an empty monitor.
            int maxColumns = work.Width / spacing.X;
            int maxRows = work.Height / spacing.Y;
            for (int row = maxRows - 1; row >= 0; row--)
            {
                for (int column = maxColumns - 1; column >= 0; column--)
                {
                    if (column >= maxColumns || row >= maxRows) continue;
                    var point = (X: work.X + sample.Key.X + column * spacing.X, Y: work.Y + sample.Key.Y + row * spacing.Y);
                    if (!work.Contains(point.X, point.Y)) continue;
                    if ((long)point.X + current.IconSize > work.Right || (long)point.Y + current.IconSize > work.Bottom) continue;
                    if (!occupied.Any(i => Overlaps(i.X, i.Y, point.X, point.Y, radius.X, radius.Y)))
                        return point;
                }
            }
        }
        throw new InvalidOperationException("没有找到能校准且空闲的桌面网格，已取消本次收纳。");
    }

    private void CheckTargetCollisions(CollectionPlan plan, DesktopSnapshot before)
    {
        var moving = plan.VisibleTargets.Select(i => i.Id).Concat(plan.Moves.Select(m => m.Source)).ToHashSet(Paths);
        var untouched = before.Icons.Where(i => !moving.Contains(i.Id)).ToArray();
        var radius = CollisionRadius(before);
        foreach (var target in plan.VisibleTargets)
            if (untouched.Any(i => Overlaps(i.X, i.Y, target.X, target.Y, radius.X, radius.Y)))
                throw new InvalidOperationException($"预设位置与另一个保持原样的图标重叠（{target.Name}）。请先移开重叠项目，再刷新预览。");
    }

    private void CheckNativePreflight(CollectionPlan plan, DesktopSnapshot before)
    {
        var check = plan.VisibleTargets.Count > 0 ? plan.VisibleTargets : before.Icons.Take(1).ToList();
        if (check.Count > 0)
            RequireRestored(desktop.Restore(before with { Icons = check }, true, skipOffscreen: true), check.Count,
                requirePositions: false, allowSkipped: true);
    }

    private void VerifyUndoGridPreflight(DesktopSnapshot current, IReadOnlyList<DesktopIcon> desiredTargets)
    {
        if ((current.FolderFlags & 0x4) == 0 || desiredTargets.Count == 0) return;
        var spacing = desktop.GetGridSpacing();
        if (spacing.X <= 0 || spacing.Y <= 0) return;
        var targetPairs = desiredTargets
            .Where(t => NativeDesktop.IsWithinMonitorBounds(t.X, t.Y, current.Monitors, current.IconSize))
            .Select(t => (t.Id, new Point(t.X, t.Y)))
            .ToArray();
        if (targetPairs.Length == 0) return;
        var positions = current.Icons.ToDictionary(i => i.Id, i => new Point(i.X, i.Y), Paths);
        NativeDesktop.ValidateGridTargets(positions, targetPairs, current.Monitors, spacing);
    }

    private void CheckUndoCollisions(CollectionPlan plan, DesktopSnapshot current, IReadOnlyList<DesktopIcon> desiredTargets)
    {
        var movingIds = desiredTargets.Select(i => i.Id).ToHashSet(Paths);
        bool removeFolder = plan.FolderPath.Length > 0 && Directory.Exists(plan.FolderPath)
            && Directory.EnumerateFileSystemEntries(plan.FolderPath).All(entry => plan.Moves.Any(m => Paths.Equals(m.Destination, entry)));
        var untouched = current.Icons.Where(i => !movingIds.Contains(i.Id)
            && !(removeFolder && Paths.Equals(i.Id, plan.FolderPath))).ToArray();
        var radius = CollisionRadius(current);
        foreach (var target in desiredTargets)
            if (untouched.Any(i => Overlaps(i.X, i.Y, target.X, target.Y, radius.X, radius.Y)))
                throw new InvalidOperationException("新的或保留的桌面项目占用了收纳前的位置，请先移开该项目再撤回。文件尚未移动。");
    }

    private (int X, int Y) CollisionRadius(DesktopSnapshot snapshot, (int X, int Y)? knownSpacing = null)
    {
        if ((snapshot.FolderFlags & 0x4) == 0)
            return (snapshot.IconSize, snapshot.IconSize);
        var spacing = knownSpacing ?? (snapshot.GridSpacingX > 0 && snapshot.GridSpacingY > 0
            ? (snapshot.GridSpacingX, snapshot.GridSpacingY)
            : desktop.GetGridSpacing());
        return (Math.Max(snapshot.IconSize, spacing.X), Math.Max(snapshot.IconSize, spacing.Y));
    }

    private static bool Overlaps(int ax, int ay, int bx, int by, int radiusX, int radiusY) =>
        Math.Abs((long)ax - bx) < radiusX && Math.Abs((long)ay - by) < radiusY;

    private void EnsureNotSelfDirectoryOrExecutable(string fullSource)
    {
        if (ContainsOrEqualsPath(fullSource, store.RootPath))
            throw new InvalidOperationException("软件数据目录不能移入收纳文件夹。");
        if (ContainsOrEqualsPath(fullSource, AppContext.BaseDirectory))
            throw new InvalidOperationException("程序自身目录不能移入收纳文件夹。");
        if (Environment.ProcessPath is { Length: > 0 } processPath
            && ContainsOrEqualsPath(fullSource, Path.GetFullPath(processPath)))
            throw new InvalidOperationException("正在运行的程序文件不能移入收纳文件夹。");
    }

    private static bool ContainsOrEqualsPath(string candidateContainer, string targetPath)
    {
        if (string.IsNullOrWhiteSpace(candidateContainer) || string.IsNullOrWhiteSpace(targetPath)) return false;
        string container = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateContainer));
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        if (Paths.Equals(container, target)) return true;
        return target.StartsWith(container + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsurePlainFolder(CollectionPlan plan)
    {
        if (plan.Moves.Count == 0) return;
        var attributes = File.GetAttributes(plan.FolderPath);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("收纳文件夹已变成其他类型或链接跳转，保持原样，请检查操作清单。");
    }

    private void ValidatePlan(CollectionPlan plan)
    {
        if (plan is null || plan.Before is null || plan.Before.Icons is null || plan.Before.Monitors is null
            || plan.VisibleTargets is null || plan.Moves is null || plan.MissingIcons is null || plan.SkippedIcons is null
            || plan.DesktopRoot is null || plan.OperationDirectory is null || plan.FolderPath is null || plan.SourceName is null
            || plan.Before.Monitors.Count is < 1 or > 16 || plan.Before.Icons.Count > 20000
            || plan.VisibleTargets.Count > 20000 || plan.Moves.Count > 20000 || plan.Before.IconSize is < 8 or > 1024
            || (plan.VisibleTargets.Count == 0 && plan.Moves.Count == 0)
            || plan.Before.Monitors.Any(m => m is null || m.Width <= 0 || m.Height <= 0)
            || plan.Before.Icons.Any(i => i is null || string.IsNullOrWhiteSpace(i.Id))
            || plan.VisibleTargets.Any(i => i is null || string.IsNullOrWhiteSpace(i.Id))
            || plan.Moves.Any(m => m is null || m.Source is null || m.Destination is null
                || m.Fingerprint is null || m.Fingerprint.Length != 64 || m.Fingerprint.Any(c => !Uri.IsHexDigit(c)))
            || plan.MissingIcons.Any(i => i is null) || plan.SkippedIcons.Any(i => i is null))
            throw new InvalidDataException("收纳操作清单损坏，未执行文件移动。");
        if (!Guid.TryParseExact(plan.Id, "N", out _) || !Paths.Equals(Path.GetFullPath(plan.DesktopRoot), desktopRoot)
            || !Paths.Equals(Path.GetFullPath(plan.OperationDirectory), Path.Combine(operationsRoot, plan.Id)))
            throw new InvalidDataException("收纳操作路径无效。");
        var beforeIds = plan.Before.Icons.Select(i => i.Id).ToHashSet(Paths);
        if (beforeIds.Count != plan.Before.Icons.Count
            || plan.VisibleTargets.Any(i => !beforeIds.Contains(i.Id))
            || plan.Moves.Any(m => !beforeIds.Contains(m.Source))
            || plan.VisibleTargets.Select(i => (i.X, i.Y)).Distinct().Count() != plan.VisibleTargets.Count
            || (plan.Moves.Count == 0 && plan.FolderPath.Length != 0))
            throw new InvalidDataException("收纳操作中的项目身份、位置或文件夹记录无效。");
        if (plan.Moves.Count > 0 && !IsDirectChild(plan.FolderPath, desktopRoot))
            throw new InvalidDataException("收纳文件夹必须位于当前用户桌面内。");
        var ids = new HashSet<string>(Paths);
        foreach (var icon in plan.VisibleTargets)
            if (!ids.Add(icon.Id) || !NativeDesktop.IsWithinMonitorBounds(icon.X, icon.Y, plan.Before.Monitors, plan.Before.IconSize))
                throw new InvalidDataException("目标图标重复或位于屏幕外。");
        foreach (var move in plan.Moves)
        {
            if (!IsDirectChild(move.Source, desktopRoot) || !IsDirectChild(move.Destination, plan.FolderPath)
                || !Paths.Equals(Path.GetFileName(move.Source), Path.GetFileName(move.Destination)) || !ids.Add(move.Source))
                throw new InvalidDataException("文件移动范围或项目标识无效。");
            if (ContainsOrEqualsPath(move.Source, store.RootPath) || ContainsOrEqualsPath(move.Source, AppContext.BaseDirectory))
                throw new InvalidDataException("收纳清单包含受保护的程序或数据目录。");
        }
        if (plan.Moves.Count > 0 && Exists(plan.FolderPath)) EnsurePlainFolder(plan);
    }

    private CollectionPlan RequireUndoablePlan()
    {
        var latest = InspectLatestOperation() ?? throw new InvalidOperationException("没有可以撤回的收纳记录。");
        if (latest.Stage == "undone")
            throw new InvalidOperationException("最近一次收纳已经撤回，不会自动越过它撤回更早的历史记录。");
        if (latest.Stage is "rolled-back" or "acknowledged")
            throw new InvalidOperationException("最近一次收纳已回滚或已确认处理，没有可撤回的最近收纳。");
        if (latest.Stage != "completed" || latest.Plan is null)
            throw new InvalidOperationException($"最近一次收纳操作未正常完成（状态：{latest.Stage}），请先在主窗口处理未完成记录后再操作。");
        return latest.Plan;
    }

    private LatestJournalEntry? InspectLatestOperation()
    {
        if (!Directory.Exists(operationsRoot)) return null;
        LatestJournalEntry? newest = null;
        foreach (string directory in Directory.EnumerateDirectories(operationsRoot))
        {
            string folderId = Path.GetFileName(directory);
            if (!Guid.TryParseExact(folderId, "N", out _)) continue;
            string file = Path.Combine(directory, "operation.json");
            if (!File.Exists(file)) continue;
            DateTimeOffset fallbackCreated = new(Directory.GetCreationTimeUtc(directory), TimeSpan.Zero);
            LatestJournalEntry candidate;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 32L * 1024 * 1024)
                {
                    candidate = new LatestJournalEntry(folderId, file, fallbackCreated, "oversized", null);
                }
                else
                {
                    var plan = JsonSerializer.Deserialize<CollectionPlan>(File.ReadAllText(file), Json);
                    if (plan is null || !Paths.Equals(plan.Id, folderId) || string.IsNullOrWhiteSpace(plan.Stage))
                    {
                        candidate = new LatestJournalEntry(folderId, file, fallbackCreated, "corrupt", null);
                    }
                    else if (plan.Stage == "prepared")
                    {
                        continue;
                    }
                    else
                    {
                        // Determine the globally latest operation strictly by occurrence time (CreatedAt),
                        // so acknowledging or rolling back an older failed record never blocks undoing a newer completed one.
                        var ts = plan.CreatedAt != default ? plan.CreatedAt : fallbackCreated;
                        candidate = new LatestJournalEntry(plan.Id, file, ts, plan.Stage, plan);
                    }
                }
            }
            catch (Exception e) when (IsHandledPlanError(e))
            {
                candidate = new LatestJournalEntry(folderId, file, fallbackCreated, "corrupt", null);
            }

            if (newest is null
                || candidate.SortKey > newest.SortKey
                || (candidate.SortKey == newest.SortKey && StringComparer.Ordinal.Compare(candidate.Id, newest.Id) > 0))
            {
                newest = candidate;
            }
        }
        return newest;
    }

    private void PruneTerminalOperations()
    {
        if (!Directory.Exists(operationsRoot)) return;
        var terminal = new List<(DateTimeOffset SortKey, string Id, string DirectoryPath)>();
        foreach (string directory in Directory.EnumerateDirectories(operationsRoot))
        {
            string folderId = Path.GetFileName(directory);
            if (!Guid.TryParseExact(folderId, "N", out _) || !IsDirectChild(directory, operationsRoot)) continue;
            string file = Path.Combine(directory, "operation.json");
            if (!File.Exists(file)) continue;
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 32L * 1024 * 1024) continue;
                var plan = JsonSerializer.Deserialize<CollectionPlan>(File.ReadAllText(file), Json);
                if (plan is null || !Paths.Equals(plan.Id, folderId) || !PrunableStages.Contains(plan.Stage)) continue;
                terminal.Add((plan.UpdatedAt ?? plan.CompletedAt ?? plan.CreatedAt, folderId, directory));
            }
            catch (Exception e) when (IsHandledPlanError(e)) { }
        }
        foreach (var obsolete in terminal
                     .OrderByDescending(entry => entry.SortKey)
                     .ThenByDescending(entry => entry.Id, StringComparer.Ordinal)
                     .Skip(MaxRetainedTerminalOperations))
        {
            try { Directory.Delete(obsolete.DirectoryPath, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private bool IsJournalStampCurrent()
    {
        if (ComputeDirectorySignature() != cachedDirectorySignature)
            return false;
        if (cachedJournalPath is null)
            return cachedDirectorySignature == 0;
        try
        {
            var info = new FileInfo(cachedJournalPath);
            return info.Exists && info.LastWriteTimeUtc == cachedJournalWriteUtc && info.Length == cachedJournalLength;
        }
        catch (IOException) { return false; }
    }

    private void RecordJournalStamp(string? journalPath)
    {
        cachedDirectorySignature = ComputeDirectorySignature();
        cachedJournalPath = journalPath;
        if (journalPath is null)
        {
            cachedJournalWriteUtc = default;
            cachedJournalLength = -1;
            return;
        }
        try
        {
            var info = new FileInfo(journalPath);
            cachedJournalWriteUtc = info.Exists ? info.LastWriteTimeUtc : default;
            cachedJournalLength = info.Exists ? info.Length : -1;
        }
        catch (IOException)
        {
            cachedJournalWriteUtc = default;
            cachedJournalLength = -1;
        }
    }

    private ulong ComputeDirectorySignature()
    {
        if (!Directory.Exists(operationsRoot)) return 0;
        try
        {
            ulong hash = 14695981039346656037UL;
            ulong sum = 0;
            ulong count = 0;
            foreach (string directory in Directory.EnumerateDirectories(operationsRoot))
            {
                string name = Path.GetFileName(directory);
                ulong itemHash = 14695981039346656037UL;
                foreach (char c in name)
                {
                    itemHash ^= char.ToUpperInvariant(c);
                    itemHash *= 1099511628211UL;
                }
                var journalInfo = new FileInfo(Path.Combine(directory, "operation.json"));
                if (journalInfo.Exists)
                {
                    itemHash ^= (ulong)journalInfo.LastWriteTimeUtc.Ticks;
                    itemHash *= 1099511628211UL;
                    itemHash ^= (ulong)journalInfo.Length;
                    itemHash *= 1099511628211UL;
                }
                // Order-independent mixing so filesystem enumeration order never causes spurious misses.
                hash ^= itemHash;
                sum += itemHash;
                count++;
            }
            return count == 0 ? 0 : (hash ^ sum ^ (count * 0x9E3779B97F4A7C15UL)) | 1UL;
        }
        catch (IOException) { return ulong.MaxValue; }
    }

    private string OperationJournalPath(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId) || !Guid.TryParseExact(operationId, "N", out _))
            throw new InvalidDataException("收纳操作编号无效。");
        return Path.Combine(operationsRoot, operationId, "operation.json");
    }

    private void Save(CollectionPlan plan)
    {
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(plan.OperationDirectory);
        Write(Path.Combine(plan.OperationDirectory, "operation.json"), plan);
    }

    private void TrySave(CollectionPlan plan)
    {
        try { Save(plan); }
        catch (Exception) { /* Disk-full or transient lock must never mask the primary rollback outcome. */ }
    }

    private static bool IsHandledPlanError(Exception e) =>
        e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    private static CollectionResult Result(CollectionPlan p, int positioned, int moved, string? savedId, string details) =>
        new(positioned, moved, p.MissingIcons.Count, p.SkippedIcons.Count, p.FolderPath, p.OperationDirectory, savedId, details);

    private static DesktopSnapshot Copy(DesktopSnapshot s) => s with { Icons = s.Icons.ToList(), Monitors = s.Monitors.ToList() };

    private static bool Equivalent(DesktopSnapshot a, DesktopSnapshot b) => a.IconSize == b.IconSize && a.FolderFlags == b.FolderFlags
        && a.GridSpacingX == b.GridSpacingX && a.GridSpacingY == b.GridSpacingY
        && NativeDesktop.TopologyMatches(a.Monitors, b.Monitors) && a.Icons.Count == b.Icons.Count
        && a.Icons.OrderBy(i => i.Id, Paths).SequenceEqual(b.Icons.OrderBy(i => i.Id, Paths));

    private static void VerifyTargets(DesktopSnapshot current, IReadOnlyList<DesktopIcon> targets,
        IReadOnlyList<MonitorState> monitors, int iconSize)
    {
        var byId = current.Icons.ToDictionary(i => i.Id, Paths);
        foreach (var target in targets)
        {
            if (!NativeDesktop.IsWithinMonitorBounds(target.X, target.Y, monitors, iconSize)) continue;
            if (!byId.TryGetValue(target.Id, out var actual) || actual.X != target.X || actual.Y != target.Y)
                throw new InvalidOperationException("图标位置回读核验失败。");
        }
    }

    private static void VerifyUntouched(CollectionPlan plan, DesktopSnapshot final)
    {
        var changed = plan.VisibleTargets.Select(i => i.Id).Concat(plan.Moves.Select(m => m.Source)).ToHashSet(Paths);
        VerifyTargets(final, plan.Before.Icons.Where(i => !changed.Contains(i.Id)).ToList(), final.Monitors, final.IconSize);
    }

    private static void RequireRestored(RestoreResult result, int count, bool requirePositions = true, bool allowSkipped = false)
    {
        int expectedMatched = allowSkipped ? count - result.Skipped : count;
        if (result.Matched != expectedMatched || result.Missing != 0 || (!allowSkipped && result.Skipped != 0)
            || (requirePositions && result.Moved != expectedMatched))
            throw new InvalidOperationException("图标匹配或位置核验未全部通过：" + result.Details);
    }

    private DesktopSnapshot WaitFor(Func<DesktopSnapshot, bool> ready)
    {
        for (int attempt = 0; attempt < 24; attempt++)
        {
            if (attempt > 0) Thread.Sleep(150);
            try { var snapshot = desktop.Capture(); if (ready(snapshot)) return snapshot; }
            catch (InvalidOperationException) { }
        }
        throw new TimeoutException("桌面内容尚未稳定，请稍后再试。");
    }

    private static bool IsDirectChild(string path, string parent)
    {
        try { return Path.IsPathFullyQualified(path) && Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.GetFullPath(parent)); }
        catch (ArgumentException) { return false; }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static int Mod(int value, int divisor) => (value % divisor + divisor) % divisor;
    private static string Short(string value) => value.Length > 80 ? value[..80] : value;

    private static void Move(string source, string destination, bool directory)
    {
        if (Exists(destination)) throw new IOException("目标已有同名项目，不会覆盖：" + destination);
        if (directory) Directory.Move(source, destination);
        else File.Move(source, destination, overwrite: false);
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || name != name.Trim() || name.EndsWith('.')
            || name.Any(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c))
            || name is "." or ".."
            || System.Text.RegularExpressions.Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("请输入有效的收纳文件夹名称（1–80个字符，不能包含路径或保留名称）。");
    }

    private static string Fingerprint(string path, bool directory, out long totalBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Exists(path)) throw new FileNotFoundException("项目已不存在。", path);
        long bytes = 0;
        int count = 0;
        var lines = new List<string>();
        var pending = new Stack<string>();
        pending.Push(path);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string entry = pending.Pop();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("文件夹包含链接跳转，保持原样。");
                if (++count > 10000)
                    throw new InvalidOperationException("文件夹超过10000项，请手动收纳此文件夹。");
                bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (entry == path && isDirectory != directory)
                    throw new IOException("项目类型发生变化。");
                string relative = directory ? Path.GetRelativePath(path, entry) : ".";
                if (isDirectory)
                {
                    lines.Add("D\0" + relative);
                    foreach (string child in Directory.EnumerateFileSystemEntries(entry)) pending.Push(child);
                }
                else
                {
                    using var stream = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read);
                    long length = stream.Length;
                    bytes = checked(bytes + length);
                    if (bytes > MaxItemBytes)
                        throw new InvalidOperationException("项目超过2GB，请手动收纳此项目。");
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        sha.AppendData(buffer.AsSpan(0, read));
                    }
                    lines.Add("F\0" + relative + "\0" + length + "\0" + Convert.ToHexString(sha.GetHashAndReset()));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        totalBytes = bytes;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines.Order(StringComparer.Ordinal)))));
    }

    private static void RemoveEmptyOwnFolder(CollectionPlan p)
    {
        if (p.FolderPath.Length > 0 && IsDirectChild(p.FolderPath, p.DesktopRoot)
            && Directory.Exists(p.FolderPath) && !Directory.EnumerateFileSystemEntries(p.FolderPath).Any())
            Directory.Delete(p.FolderPath, recursive: false);
    }

    private static void Write<T>(string path, T value) => WriteText(path, JsonSerializer.Serialize(value, Json));
    private static void WriteText(string path, string text) => LayoutStore.AtomicWriteText(path, text);

    private sealed record LatestJournalEntry(
        string Id, string JournalPath, DateTimeOffset SortKey, string Stage, CollectionPlan? Plan);

    private sealed class WindowsCollectionDesktop : ICollectionDesktop
    {
        public DesktopSnapshot Capture() => NativeDesktop.Capture();
        public RestoreResult Restore(DesktopSnapshot snapshot, bool verifyOnly, bool skipOffscreen = false) =>
            NativeDesktop.Restore(snapshot, verifyOnly: verifyOnly, skipOffscreen: skipOffscreen);
        public (int X, int Y) GetGridSpacing() => NativeDesktop.GetGridSpacing();
        public IReadOnlyList<Rectangle> GetWorkingAreas() =>
            NativeDesktop.GetMonitors().Select(m => m.GetEffectiveWorkArea()).ToArray();
    }
}
