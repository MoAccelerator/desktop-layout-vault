using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>Offline integration checks. Only isolated temporary folders and a fake Shell adapter are used.</summary>
internal static class CollectionVerification
{
    public static void Run(Action<string, Action> test)
    {
        string? probeWorkspace = null;

        test("collect-offscreen-file-preserves-unrelated-icons", () =>
        {
            using var f = new Fixture();
            probeWorkspace = f.Workspace;
            var plan = f.Prepare();
            const string sourcePreset = "{\"kind\":\"offline-test\",\"preserve\":\"原始预设\"}";
            plan.SourcePresetJson = sourcePreset;
            var result = f.Engine.Execute(plan);
            Require(result.Collected == 1 && result.Positioned >= 1, "收纳或摆放数量错误。");
            Require(!File.Exists(f.Extra) && File.ReadAllText(Path.Combine(result.FolderPath, "extra.txt")) == "collect me", "收纳文件内容丢失。");
            Require(File.ReadAllText(f.Unrelated) == "keep outside preset" && f.Desktop.PositionOf(f.Unrelated) == (210, 10), "预设之外的图标被改动。");
            Require(f.Desktop.PositionOf(f.Primary) == (310, 210), "已接屏幕图标没有恢复到目标。");
            Require(Directory.Exists(result.OperationDirectory) && f.Store.LoadAll().Any(s => s.Id == result.SavedLayoutId), "缺少操作记录或完成后布局。");
            Require(File.ReadAllText(Path.Combine(result.OperationDirectory, "source-preset.json")) == sourcePreset, "执行前没有原样备份源预设。");
        });
        test("collect-fixture-cleans-temporary-workspace-on-dispose", () =>
            Require(probeWorkspace is not null && !Directory.Exists(probeWorkspace), "测试 Fixture 未在退出时清理临时目录。"));
        test("collect-directory-keeps-nested-content", () =>
        {
            using var f = new Fixture();
            var tree = Path.Combine(f.Root, "extra-folder");
            Directory.CreateDirectory(Path.Combine(tree, "nested"));
            File.WriteAllText(Path.Combine(tree, "nested", "child.txt"), "nested data");
            var plan = f.Engine.Prepare("目录预设", f.Desktop.Capture(), f.Targets, new[] { new DesktopIcon(tree, "extra-folder", 0, 0) }, "目录收纳");
            var result = f.Engine.Execute(plan);
            Require(!Directory.Exists(tree) && File.ReadAllText(Path.Combine(result.FolderPath, "extra-folder", "nested", "child.txt")) == "nested data", "目录树未完整收纳。");
        });
        test("collect-missing-and-system-items-reported-without-moving", () =>
        {
            using var f = new Fixture();
            const string virtualId = "::{collection-test-system-item}";
            f.Desktop.VirtualIcons.Add(new(virtualId, "测试系统图标", 410, 10));
            var missing = Path.Combine(f.Root, "already-absent.txt");
            var plan = f.Engine.Prepare("系统与缺失项", f.Desktop.Capture(), f.Targets,
                new[] { new DesktopIcon(virtualId, "测试系统图标", 0, 0), new DesktopIcon(missing, "已不存在", 0, 0) }, "缺失收纳");
            Require(plan.Moves.Count == 0 && plan.MissingIcons.Count >= 1 && plan.SkippedIcons.Count >= 1, "未报告缺失或不可移动系统图标。");
            var result = f.Engine.Execute(plan);
            Require(result.Collected == 0 && !Directory.EnumerateDirectories(f.Root).Any(), "没有可移动项时不应创建空文件夹。");
        });
        test("collect-already-absent-items-do-not-create-empty-folder", () =>
        {
            using var f = new Fixture();
            var plan = f.Engine.Prepare("已收纳的预设", f.Desktop.Capture(), f.Targets,
                new[] { new DesktopIcon(Path.Combine(f.Root, "old.txt"), "old", 0, 0) }, "不应创建");
            f.Engine.Execute(plan);
            Require(!Directory.EnumerateDirectories(f.Root).Any(), "重复应用缺失项生成了空收纳文件夹。");
            Require(File.Exists(f.Extra) && File.Exists(f.Unrelated), "不属于本次屏幕外集合的文件被收纳。");
        });
        test("collect-source-content-change-blocks-apply", () =>
        {
            using var f = new Fixture();
            var plan = f.Prepare();
            File.AppendAllText(f.Extra, " changed later");
            Reject(() => f.Engine.Execute(plan), "发生变化");
            Require(File.ReadAllText(f.Extra) == "collect me changed later", "源文件变化后仍移动或覆盖了文件。");
            Require(f.Desktop.PositionOf(f.Primary) == (10, 10), "预检失败仍改动了图标位置。");
        });
        test("collect-existing-destination-never-overwritten", () =>
        {
            using var f = new Fixture();
            var plan = f.Prepare();
            Directory.CreateDirectory(plan.FolderPath);
            var destination = Path.Combine(plan.FolderPath, "extra.txt");
            File.WriteAllText(destination, "existing destination");
            Reject(() => f.Engine.Execute(plan));
            Require(File.ReadAllText(f.Extra) == "collect me" && File.ReadAllText(destination) == "existing destination", "已有目标或源文件被覆盖。");
        });
        test("collect-partial-position-failure-rolls-files-and-positions-back", () =>
        {
            using var f = new Fixture();
            var plan = f.Prepare();
            f.Desktop.FailNextPositioning = true;
            Reject(() => f.Engine.Execute(plan), "已撤回");
            Require(File.Exists(f.Extra) && File.ReadAllText(f.Extra) == "collect me", "失败后未移回源文件。");
            Require(!Directory.Exists(plan.FolderPath) && f.Desktop.PositionOf(f.Primary) == (10, 10), "失败后文件夹或原图标布局未撤回。");
        });
        test("collect-undo-restores-original-file-and-layout", () =>
        {
            using var f = new Fixture();
            var done = f.Engine.Execute(f.Prepare());
            Require(f.Engine.CanUndo, "完成收纳后不能撤回。");
            var summary = f.Engine.GetLatestUndoSummary();
            Require(summary is not null && summary.MoveCount == 1 && summary.AffectedIconCount == 2, "撤回摘要统计错误。");
            f.Engine.UndoLatest();
            Require(File.Exists(f.Extra) && !Directory.Exists(done.FolderPath), "撤回没有恢复文件原路径。");
            Require(f.Desktop.PositionOf(f.Primary) == (10, 10) && f.Desktop.PositionOf(f.Extra) == (110, 10), "撤回没有恢复原布局。");
        });
        test("collect-undo-conflict-preserves-both-files", () =>
        {
            using var f = new Fixture();
            var done = f.Engine.Execute(f.Prepare());
            File.WriteAllText(f.Extra, "new file at original path");
            Reject(() => f.Engine.UndoLatest(), "同名项目");
            Require(File.ReadAllText(f.Extra) == "new file at original path" && File.ReadAllText(Path.Combine(done.FolderPath, "extra.txt")) == "collect me", "撤回冲突时覆盖或丢失文件。");
        });
        test("collect-path-traversal-folder-name-rejected", () =>
        {
            using var f = new Fixture();
            Reject(() => f.Engine.Prepare("无效目录", f.Desktop.Capture(), f.Targets,
                new[] { new DesktopIcon(f.Extra, "extra", 0, 0) }, "..\\outside"), "收纳文件夹名称");
            Require(File.Exists(f.Extra), "拒绝路径时不应移动文件。");
        });
        test("collect-directory-content-change-blocks-apply", () =>
        {
            using var f = new Fixture();
            string tree = Path.Combine(f.Root, "tree");
            Directory.CreateDirectory(tree); File.WriteAllText(Path.Combine(tree, "child.txt"), "original");
            var plan = f.Engine.Prepare("变化目录", f.Desktop.Capture(), f.Targets, new[] { new DesktopIcon(tree, "tree", 0, 0) }, "目录变更");
            File.WriteAllText(Path.Combine(tree, "new.txt"), "new child");
            Reject(() => f.Engine.Execute(plan), "发生变化");
            Require(Directory.Exists(tree) && File.ReadAllText(Path.Combine(tree, "new.txt")) == "new child", "目录内容变更后仍然执行了移动。");
        });
        test("collect-repeated-folder-name-allocates-independent-folder", () =>
        {
            using var f = new Fixture();
            var first = f.Engine.Execute(f.Prepare());
            File.WriteAllText(f.Extra, "second content");
            var secondPlan = f.Prepare();
            Require(!string.Equals(first.FolderPath, secondPlan.FolderPath, StringComparison.OrdinalIgnoreCase), "重复收纳复用了旧目标文件夹。");
            var second = f.Engine.Execute(secondPlan);
            Require(File.ReadAllText(Path.Combine(first.FolderPath, "extra.txt")) == "collect me" && File.ReadAllText(Path.Combine(second.FolderPath, "extra.txt")) == "second content", "重复收纳覆盖了第一次的内容。");
        });
        test("collect-all-offscreen-uses-before-layout-grid-baseline", () =>
        {
            using var f = new Fixture();
            var before = f.Desktop.Capture();
            var plan = f.Engine.Prepare("全部屏幕未接入", before, Array.Empty<DesktopIcon>(), before.Icons, "全部收纳");
            var result = f.Engine.Execute(plan);
            var final = f.Desktop.Capture();
            Require(result.Collected == 3 && result.Positioned == 0 && final.Icons.Count == 1, "全部屏幕外项目未完整收纳或产生多余图标。");
            var folder = final.Icons.Single();
            Require(folder.Id == result.FolderPath && folder.X % 100 == 10 && folder.Y % 100 == 10, "所有原图标移走后没有按收纳前基准摆放文件夹。");
            Require(File.ReadAllText(Path.Combine(result.FolderPath, "primary.txt")) == "primary content"
                && File.ReadAllText(Path.Combine(result.FolderPath, "extra.txt")) == "collect me"
                && File.ReadAllText(Path.Combine(result.FolderPath, "unrelated.txt")) == "keep outside preset", "全部收纳后内容丢失。");
        });
        test("collect-corrupt-completed-journal-does-not-break-undo-detection", () =>
        {
            using var f = new Fixture();
            var result = f.Engine.Execute(f.Prepare());
            string journal = Path.Combine(result.OperationDirectory, "operation.json");
            var original = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journal))!;
            foreach (string field in new[] { "before", "moves", "visibleTargets", "missingIcons", "skippedIcons" })
            {
                var corrupt = original.DeepClone(); corrupt[field] = null;
                File.WriteAllText(journal, corrupt.ToJsonString());
                f.Engine.InvalidateCache();
                Require(!f.Engine.CanUndo, "损坏清单仍被视为可撤回：" + field);
            }
            Require(File.ReadAllText(Path.Combine(result.FolderPath, "extra.txt")) == "collect me", "读取损坏清单时改动了已收纳文件。");
        });
        test("collect-undo-new-icon-at-old-position-blocks-before-file-moves", () =>
        {
            using var f = new Fixture();
            var result = f.Engine.Execute(f.Prepare());
            string intruder = Path.Combine(f.Root, "new-at-old-position.txt");
            File.WriteAllText(intruder, "keep new item");
            f.Desktop.SetPosition(intruder, 10, 10);
            Reject(() => f.Engine.UndoLatest(), "占用了收纳前的位置");
            Require(!File.Exists(f.Extra) && File.ReadAllText(Path.Combine(result.FolderPath, "extra.txt")) == "collect me", "发现新图标占位后仍执行了文件移回。");
            Require(File.ReadAllText(intruder) == "keep new item" && f.Desktop.PositionOf(intruder) == (10, 10)
                && f.Desktop.PositionOf(f.Primary) == (310, 210), "撤回冲突时改动了当前图标位置或新项目。");
        });
        test("collect-undo-nonempty-persistent-folder-at-old-slot-blocks-file-moves", () =>
        {
            using var f = new Fixture();
            var result = f.Engine.Execute(f.Prepare());
            string added = Path.Combine(result.FolderPath, "user-added.txt");
            File.WriteAllText(added, "user content added after collection");
            f.Desktop.SetPosition(result.FolderPath, 10, 10);
            Reject(() => f.Engine.UndoLatest(), "占用了收纳前的位置");
            Require(!File.Exists(f.Extra) && File.ReadAllText(Path.Combine(result.FolderPath, "extra.txt")) == "collect me", "保留文件夹占用旧位置时仍移回了收纳文件。");
            Require(File.ReadAllText(added) == "user content added after collection" && f.Desktop.PositionOf(result.FolderPath) == (10, 10)
                && f.Desktop.PositionOf(f.Primary) == (310, 210), "撤回冲突时改动了用户新加文件或当前布局。");
        });
        test("collect-undo-keeps-folder-containing-user-added-content", () =>
        {
            using var f = new Fixture();
            var result = f.Engine.Execute(f.Prepare());
            string added = Path.Combine(result.FolderPath, "user-added.txt");
            File.WriteAllText(added, "user content added after collection");
            var folderPosition = f.Desktop.PositionOf(result.FolderPath);
            f.Engine.UndoLatest();
            Require(File.ReadAllText(f.Extra) == "collect me" && !File.Exists(Path.Combine(result.FolderPath, "extra.txt")), "撤回未只移回本次收纳的项目。");
            Require(Directory.Exists(result.FolderPath) && File.ReadAllText(added) == "user content added after collection", "撤回删除了用户新增内容或其文件夹。");
            Require(f.Desktop.PositionOf(result.FolderPath) == folderPosition && f.Desktop.PositionOf(f.Primary) == (10, 10), "保留文件夹的位置或原布局不正确。");
        });

        test("projection-vertical-dual-to-primary-only-keeps-screen-ownership", () =>
        {
            var saved = SampleSaved();
            var source = CollectionProjection.FromSaved(saved);
            var current = SingleSnapshot();
            var suggested = CollectionProjection.SuggestMappings(source, current.Monitors);
            Require(suggested["saved-screen-0"] == "CURRENT" && suggested["saved-screen-1"] == null, "没有正确识别已接主屏与未接副屏。");
            var projected = CollectionProjection.Project(source, new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0], ["saved-screen-1"] = null }, current, (75, 98), Work(current));
            Require(projected.VisibleTargets.Single().Id == "primary-id" && projected.VisibleTargets.Single().X == 100 && projected.VisibleTargets.Single().Y == 200, "主屏位置换算错误。");
            Require(projected.OffscreenIcons.Single().Id == "secondary-id", "副屏项目归属错误。");
        });
        test("projection-remaps-monitor-local-pixels-to-negative-origin", () =>
        {
            var source = CollectionProjection.FromSaved(SampleSaved());
            var current = new DesktopSnapshot(new(), new() { new("CURRENT", 0, 0, 2560, 1440, true), new("LEFT", -2560, -100, 2560, 1080, false) }, 48, 0);
            var projected = CollectionProjection.Project(source, new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0], ["saved-screen-1"] = current.Monitors[1] }, current, (75, 98), Work(current));
            var secondary = projected.VisibleTargets.Single(i => i.Id == "secondary-id");
            Require(secondary.X == -2360 && secondary.Y == 180 && projected.OffscreenIcons.Count == 0, "负原点屏幕没有保留原屏内偏移。");
        });
        test("projection-ambiguous-identical-secondary-modes-not-guessed", () =>
        {
            var source = new CollectionPreset("相同副屏", 48, new()
            {
                new("p", "主屏", 2560, 1440, 96, true, new() { new("a", "a", 100, 100) }, false),
                new("s1", "副屏一", 1920, 1080, 96, false, new() { new("b", "b", 100, 100) }, false),
                new("s2", "副屏二", 1920, 1080, 96, false, new() { new("c", "c", 100, 100) }, false)
            });
            var current = new List<MonitorState> { new("P", 0, 0, 2560, 1440, true), new("A", -1920, 0, 1920, 1080, false), new("B", 2560, 0, 1920, 1080, false) };
            var mapping = CollectionProjection.SuggestMappings(source, current);
            Require(mapping["p"] == "P" && mapping["s1"] == null && mapping["s2"] == null, "歧义副屏被未经确认自动匹配。");
        });
        test("projection-corrupt-source-identity-and-outside-position-rejected", () =>
        {
            var saved = SampleSaved();
            saved.Snapshot.Icons.Add(saved.Snapshot.Icons[0]);
            Reject(() => CollectionProjection.FromSaved(saved));
            saved = SampleSaved();
            saved.Snapshot.Icons.Add(new("outside", "outside", 99999, 99999));
            Reject(() => CollectionProjection.FromSaved(saved));
        });
        test("projection-two-source-screens-cannot-target-one-current-screen", () =>
        {
            var saved = SampleSaved();
            var source = CollectionProjection.FromSaved(saved);
            var current = SingleSnapshot();
            Reject(() => CollectionProjection.Project(source, new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0], ["saved-screen-1"] = current.Monitors[0] }, current, (75, 98), Work(current)), "同一块当前屏幕");
        });
        test("projection-grid-calibrates-current-monitor-without-old-origin-guess", () =>
        {
            var source = GridPreset();
            var current = GridSnapshot();
            var result = CollectionProjection.Project(source, new Dictionary<string, MonitorState?> { ["g0"] = current.Monitors[0], ["g1"] = null }, current, (100, 100), Work(current));
            Require(result.VisibleTargets.Single().X == 313 && result.VisibleTargets.Single().Y == 202, "网格基准未按当前图标校准。");
            Require(result.OffscreenIcons.Single().Id == "grid-offscreen" && result.Warnings.Count > 0, "丢失网格屏幕归属或未说明历史像素信息不确定。");
        });
        test("projection-grid-workarea-and-calibration-mismatch-blocked", () =>
        {
            var source = GridPreset();
            var current = GridSnapshot();
            var mapping = new Dictionary<string, MonitorState?> { ["g0"] = current.Monitors[0], ["g1"] = null };
            Reject(() => CollectionProjection.Project(source, mapping, current, (100, 100), new Dictionary<string, Rectangle> { ["GRID"] = new(0, 0, 400, 200) }));
            current = current with { Icons = new() { current.Icons[0] } };
            Reject(() => CollectionProjection.Project(source, mapping, current, (100, 100), Work(current)));
        });
        test("projection-confirmed-recovery-loads-local-grids-with-unknown-dpi", () =>
        {
            using var f = new Fixture();
            var temp = Path.Combine(f.Workspace, "recovery-source-test.json");
            File.WriteAllText(temp, """
                {"kind":"historical-grid-candidate","sourceSha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                 "recordIndex":8,"recordOffset":100,"recordEnd":200,"notYetAnAbsolutePixelSnapshot":true,
                 "userConfirmation":{"gridArrangementConfirmedByUser":true,"primary":{"width":2560,"height":1440},"secondary":{"width":2560,"height":1080,"positionRelativeToPrimary":"above"}},
                 "grids":[{"index":0,"columns":34,"rows":10,"nativeFlag":0,"icons":[{"id":"recovered-secondary","name":"副屏","column":19,"row":9}]},
                          {"index":1,"columns":34,"rows":14,"nativeFlag":1,"icons":[{"id":"recovered-primary","name":"主屏","column":1,"row":1}]}]}
                """);
            var source = CollectionProjection.FromRecovered(temp);
            var primary = source.Screens.Single(s => s.Primary);
            Require(primary.Width == 2560 && primary.Height == 1440 && primary.IsGrid && primary.Dpi == 0 && source.IconSize == 0, "历史未知DPI、图标大小或主屏身份被猜造。");
            Require(source.Screens.Single(s => !s.Primary).Icons.Single().Id == "recovered-secondary", "提取记录没有保留副屏项目。");
        });
        test("projection-regression-133-primary-100px-rows-adapt-to-98px-snap-grid", () =>
        {
            var saved = RegressionSaved(structuredSpacing: true);
            var source = CollectionProjection.FromSaved(saved);
            var current = RegressionCurrent(snapToGrid: true);
            var result = ProjectRegression(source, current);
            Require(result.VisibleTargets.Count == 133 && result.OffscreenIcons.Count == 14, "间距适配改变了主副屏项目归属。");
            foreach (var icon in result.VisibleTargets)
            {
                int index = int.Parse(icon.Id["reg-primary-".Length..]);
                Require(icon.X == 13 + index % 10 * 75 && icon.Y == 2 + index / 10 * 98, "75×100 原列行没有适配到75×98当前网格。");
                Require((icon.X - 13) % 75 == 0 && (icon.Y - 2) % 98 == 0, "适配后坐标仍不在当前对齐网格上。");
            }
            Require(result.OffscreenIcons.Select(i => i.Id).ToHashSet().SetEquals(Enumerable.Range(0, 14).Select(i => $"reg-secondary-{i:D3}")), "副屏收纳身份改变。");
            Require(result.Warnings.Any(w => w.Contains("100") && w.Contains("98")), "未说明预设与当前间距差异。");
            Require(saved.Snapshot.Icons.Single(i => i.Id == "reg-primary-130").Y == 1302, "投影修改了原预设坐标。");
        });
        test("projection-regression-snap-off-keeps-original-100px-pixel-rows", () =>
        {
            var source = CollectionProjection.FromSaved(RegressionSaved(structuredSpacing: true));
            var result = ProjectRegression(source, RegressionCurrent(snapToGrid: false));
            foreach (var icon in result.VisibleTargets)
            {
                int index = int.Parse(icon.Id["reg-primary-".Length..]);
                Require(icon.X == 13 + index % 10 * 75 && icon.Y == 2 + index / 10 * 100, "关闭对齐后仍擅自改变精确像素位置。");
            }
        });
        test("projection-regression-explicit-note-spacing-keeps-unprojected-source-json", () =>
        {
            const string note = "历史网格候选：用户指定当前屏幕映射；当前间距75×100，当前图标大小48px。";
            var source = CollectionProjection.FromSaved(RegressionSaved(structuredSpacing: false, note: note));
            var result = ProjectRegression(source, RegressionCurrent(snapToGrid: true));
            Require(result.VisibleTargets.Single(i => i.Id == "reg-primary-010").Y == 100, "旧版说明中的75×100间距没有按当前98网格适配。");
            Require(source.OriginalJson is not null, "未保留原始预设JSON。");
            using var original = JsonDocument.Parse(source.OriginalJson!);
            Require(original.RootElement.GetProperty("notes").GetString() == note, "原始说明被改写。");
            var originalIcon = original.RootElement.GetProperty("snapshot").GetProperty("icons").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "reg-primary-010");
            Require(originalIcon.GetProperty("y").GetInt32() == 102, "备份源JSON保存了投影后的98间距，而不是原100间距。");
        });
        test("collection-grid-spacing-metadata-roundtrips-through-layout-store", () =>
        {
            using var f = new Fixture();
            var original = RegressionSaved(structuredSpacing: true);
            var saved = f.Store.Save("带网格元数据", original.Snapshot);
            var read = f.Store.LoadAll().Single(s => s.Id == saved.Id);
            Require(read.Snapshot.GridSpacingX == 75 && read.Snapshot.GridSpacingY == 100, "网格元数据保存读取后丢失。");
            Require(read.Snapshot.Icons.SequenceEqual(original.Snapshot.Icons), "保存网格元数据时改变了图标像素位置。");
        });
        test("collection-one-sided-grid-spacing-metadata-rejected", () =>
        {
            using var f = new Fixture();
            var source = RegressionSaved(structuredSpacing: true).Snapshot;
            Reject(() => f.Store.Save("缺失Y间距", source with { GridSpacingY = 0 }));
            Reject(() => f.Store.Save("缺失X间距", source with { GridSpacingX = 0 }));
        });
        test("projection-legacy-unknown-spacing-cannot-infer-grid-from-coordinates", () =>
        {
            var source = CollectionProjection.FromSaved(RegressionSaved(structuredSpacing: false));
            Reject(() => ProjectRegression(source, RegressionCurrent(snapToGrid: true)));
        });
        test("projection-ambiguous-large-legacy-gaps-never-collapse-to-adjacent-cells", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "间距有歧义", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("gap-a", "A", 13, 2), new("gap-b", "B", 163, 202), new("gap-c", "C", 313, 402) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4)
            };
            var current = RegressionCurrent(snapToGrid: true);
            var source = CollectionProjection.FromSaved(saved);
            Reject(() => CollectionProjection.Project(source, new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0] }, current, (75, 98), Work(current)));
        });
        test("projection-unknown-every-other-row-cannot-be-mistaken-for-original-spacing", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "旧网格间隔未知", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("sparse-a", "A", 13, 2), new("sparse-b", "B", 88, 102), new("sparse-c", "C", 163, 202) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4)
            };
            var current = RegressionCurrent(snapToGrid: true);
            Reject(() => CollectionProjection.Project(CollectionProjection.FromSaved(saved),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0] }, current, (75, 98), Work(current)));
        });
        test("projection-left-taskbar-does-not-add-a-logical-column", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "左侧任务栏", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("left-a", "A", 113, 102), new("left-b", "B", 188, 202) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 100 }
            };
            var current = new DesktopSnapshot(new() { new("sample-a", "A", 113, 100), new("sample-b", "B", 188, 198) },
                new() { new("CURRENT", 0, 0, 2560, 1440, true) }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            var result = CollectionProjection.Project(CollectionProjection.FromSaved(saved),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0] }, current, (75, 98),
                new Dictionary<string, Rectangle> { ["CURRENT"] = new(100, 0, 2460, 1440) });
            Require(result.VisibleTargets.Single(i => i.Id == "left-a") is { X: 113, Y: 100 }
                && result.VisibleTargets.Single(i => i.Id == "left-b") is { X: 188, Y: 198 }, "左侧任务栏让逻辑列额外偏移了一列。");
        });
        test("projection-top-taskbar-does-not-add-a-logical-row", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "顶部任务栏", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("top-a", "A", 13, 102), new("top-b", "B", 88, 202) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 100 }
            };
            var current = new DesktopSnapshot(new() { new("sample-a", "A", 13, 102), new("sample-b", "B", 88, 200) },
                new() { new("CURRENT", 0, 0, 2560, 1440, true) }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            var result = CollectionProjection.Project(CollectionProjection.FromSaved(saved),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0] }, current, (75, 98),
                new Dictionary<string, Rectangle> { ["CURRENT"] = new(0, 100, 2560, 1340) });
            Require(result.VisibleTargets.Single(i => i.Id == "top-a") is { X: 13, Y: 102 }
                && result.VisibleTargets.Single(i => i.Id == "top-b") is { X: 88, Y: 200 }, "顶部任务栏让逻辑行额外偏移了一行。");
        });
        test("projection-taskbar-covered-logical-cell-is-rejected", () =>
        {
            var source = CollectionProjection.FromSaved(RegressionSaved(structuredSpacing: true));
            var current = new DesktopSnapshot(new() { new("sample-a", "A", 113, 2), new("sample-b", "B", 188, 100) },
                new() { new("CURRENT", 0, 0, 2560, 1440, true) }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            Reject(() => CollectionProjection.Project(source,
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0], ["saved-screen-1"] = null }, current, (75, 98),
                new Dictionary<string, Rectangle> { ["CURRENT"] = new(100, 0, 2460, 1440) }));
        });
        test("projection-unknown-legacy-aligned-pixels-stay-unchanged", () =>
        {
            var saved = RegressionSaved(structuredSpacing: false);
            saved.Snapshot = saved.Snapshot with
            {
                Icons = saved.Snapshot.Icons.Select(i => i.Y >= 0 ? i with { Y = 2 + (i.Y - 2) / 100 * 98 } : i).ToList()
            };
            var result = ProjectRegression(CollectionProjection.FromSaved(saved), RegressionCurrent(snapToGrid: true));
            Require(result.VisibleTargets.SequenceEqual(saved.Snapshot.Icons.Where(i => i.Y >= 0)), "已经对齐的旧版像素预设被擅自重排。");
        });
        test("collect-regression-133-snap-grid-targets-and-14-files-complete-and-undo", () =>
        {
            using var f = new Fixture();
            string root = Path.Combine(f.Root, "snap-regression");
            Directory.CreateDirectory(root);
            var saved = RegressionSaved(structuredSpacing: false, note: "当前间距75×100，当前图标大小48px。");
            saved.Snapshot = saved.Snapshot with
            {
                Icons = saved.Snapshot.Icons.Select(i => i with { Id = Path.Combine(root, i.Id + ".txt") }).ToList()
            };
            var desktop = new FakeDesktop(root) { SnapToGrid = true };
            for (int index = 0; index < saved.Snapshot.Icons.Count; index++)
            {
                var icon = saved.Snapshot.Icons[index];
                File.WriteAllText(icon.Id, icon.Name);
                desktop.SetPosition(icon.Id, 13 + (index < 133 ? 10 + index % 10 : 20) * 75, 2 + (index < 133 ? index / 10 : index - 133) * 98);
            }
            var before = desktop.Capture();
            var source = CollectionProjection.FromSaved(saved);
            var projection = ProjectRegression(source, before);
            var engine = new OffscreenCollectionEngine(f.Store, desktop, root);
            var oldTargets = saved.Snapshot.Icons.Take(133).ToList();
            Reject(() => engine.Prepare("未适配旧预设", before, oldTargets, projection.OffscreenIcons, "拒绝收纳"));
            Require(saved.Snapshot.Icons.All(i => File.Exists(i.Id)) && !Directory.Exists(Path.Combine(root, "拒绝收纳")), "旧网格预检失败后仍移动了文件。");
            var plan = engine.Prepare(source.Name, before, projection.VisibleTargets, projection.OffscreenIcons, "网格收纳");
            plan.SourcePresetJson = source.OriginalJson;
            var result = engine.Execute(plan);
            var after = desktop.Capture().Icons.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            Require(result.Collected == 14 && result.Positioned == 133 && after.Count == 134
                && after.TryGetValue(result.FolderPath, out var folder) && (folder.X - 13) % 75 == 0 && (folder.Y - 2) % 98 == 0,
                "133个主屏图标加收纳文件夹没有全部通过到位核验。");
            Require(projection.VisibleTargets.All(i => after[i.Id].X == i.X && after[i.Id].Y == i.Y), "模拟Windows吸附后的位置与适配预设不符。");
            Require(projection.OffscreenIcons.All(i => !File.Exists(i.Id) && File.ReadAllText(Path.Combine(result.FolderPath, Path.GetFileName(i.Id))) == i.Name), "14项收纳没有完整保留文件内容。");
            engine.UndoLatest();
            var restored = desktop.Capture().Icons.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            Require(before.Icons.All(i => File.Exists(i.Id) && restored[i.Id].X == i.X && restored[i.Id].Y == i.Y) && !Directory.Exists(result.FolderPath), "撤回未恢复147项文件及图标原位置。");
        });

        // v1.3.0 high-value regression suite:
        test("projection-top-taskbar-cross-multiple-boundary-100-to-98-and-reverse", () =>
        {
            // Top taskbar height 97px -> first visible row at Y = 99 (crosses 98 vs 100 boundary).
            var saved100 = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "顶部任务栏跨界100", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("row0", "R0", 13, 99), new("row1", "R1", 88, 199) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4)
                { GridSpacingX = 75, GridSpacingY = 100 }
            };
            var current98Monitor = new MonitorState("CURRENT", 0, 0, 2560, 1440, true)
            { WorkX = 0, WorkY = 97, WorkWidth = 2560, WorkHeight = 1343 };
            var current98 = new DesktopSnapshot(
                new() { new("s0", "S0", 13, 99), new("s1", "S1", 88, 197) },
                new() { current98Monitor }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            var projectedTo98 = CollectionProjection.Project(
                CollectionProjection.FromSaved(saved100),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current98Monitor },
                current98, (75, 98));
            Require(projectedTo98.VisibleTargets.Single(i => i.Id == "row0") is { X: 13, Y: 99 }
                && projectedTo98.VisibleTargets.Single(i => i.Id == "row1") is { X: 88, Y: 197 },
                "顶部任务栏 100→98 跨倍数边界发生回绕错位。");

            // Reverse 98 -> 100 with WorkArea metadata saved on MonitorState:
            var saved98 = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "顶部任务栏跨界98", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("row0", "R0", 13, 99), new("row1", "R1", 88, 197) },
                    new() { current98Monitor }, 48, 0x4)
                { GridSpacingX = 75, GridSpacingY = 98 }
            };
            var current100Monitor = new MonitorState("CURRENT", 0, 0, 2560, 1440, true)
            { WorkX = 0, WorkY = 97, WorkWidth = 2560, WorkHeight = 1343 };
            var current100 = new DesktopSnapshot(
                new() { new("s0", "S0", 13, 99), new("s1", "S1", 88, 199) },
                new() { current100Monitor }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 100 };
            var projectedTo100 = CollectionProjection.Project(
                CollectionProjection.FromSaved(saved98),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current100Monitor },
                current100, (75, 100));
            Require(projectedTo100.VisibleTargets.Single(i => i.Id == "row0") is { X: 13, Y: 99 }
                && projectedTo100.VisibleTargets.Single(i => i.Id == "row1") is { X: 88, Y: 199 },
                "顶部任务栏 98→100 反向换算发生整行偏移。");
        });
        test("projection-left-taskbar-cross-multiple-boundary-80-to-75", () =>
        {
            // Left taskbar width 65px -> first visible column at X = 78 (crosses 75 vs 80 boundary).
            var saved80 = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "左侧任务栏跨界80", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("col0", "C0", 78, 2), new("col1", "C1", 158, 102) },
                    new() { new("OLD", 0, 0, 2560, 1440, true) }, 48, 0x4)
                { GridSpacingX = 80, GridSpacingY = 100 }
            };
            var currentMonitor = new MonitorState("CURRENT", 0, 0, 2560, 1440, true)
            { WorkX = 65, WorkY = 0, WorkWidth = 2495, WorkHeight = 1440 };
            var current = new DesktopSnapshot(
                new() { new("s0", "S0", 78, 2), new("s1", "S1", 153, 100) },
                new() { currentMonitor }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            var result = CollectionProjection.Project(
                CollectionProjection.FromSaved(saved80),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = currentMonitor },
                current, (75, 98));
            Require(result.VisibleTargets.Single(i => i.Id == "col0") is { X: 78, Y: 2 }
                && result.VisibleTargets.Single(i => i.Id == "col1") is { X: 153, Y: 100 },
                "左侧任务栏 80→75 跨倍数边界发生回绕错位。");
        });
        test("projection-empty-secondary-monitor-borrows-same-dpi-phase", () =>
        {
            var saved = RegressionSaved(structuredSpacing: true);
            var source = CollectionProjection.FromSaved(saved);
            var primary = new MonitorState("PRIMARY", 0, 0, 2560, 1440, true, 96);
            var emptySecondary = new MonitorState("SECONDARY", 0, -1080, 2560, 1080, false, 96);
            var current = new DesktopSnapshot(
                new() { new("p-sample-0", "S0", 13, 2), new("p-sample-1", "S1", 88, 100) },
                new() { primary, emptySecondary }, 48, 0x4)
            { GridSpacingX = 75, GridSpacingY = 98 };

            var projected = CollectionProjection.Project(
                source,
                new Dictionary<string, MonitorState?>
                {
                    ["saved-screen-0"] = primary,
                    ["saved-screen-1"] = emptySecondary
                },
                current, (75, 98));
            Require(projected.VisibleTargets.Count == 147 && projected.OffscreenIcons.Count == 0,
                "重接空副屏时未能同时投射主副屏全部图标。");
            var firstSecondary = projected.VisibleTargets.Single(i => i.Id == "reg-secondary-000");
            Require(firstSecondary.X == 13 + 19 * 75 && firstSecondary.Y == -1080 + 2 + 9 * 98,
                "空副屏借用同 DPI 主屏基准换算后的坐标不正确。");
        });
        test("projection-2560px-column-33-right-edge-not-falsely-rejected", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "最右第34列", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new()
                {
                    new("col0", "C0", 13, 2),
                    new("col33", "C33", 13 + 33 * 75, 2 + 13 * 100) // X = 2488, 2488 + 75 = 2563 > 2560, 2488 + 48 = 2536 <= 2560
                }, new() { new("PRIMARY", 0, 0, 2560, 1440, true) }, 48, 0x4)
                { GridSpacingX = 75, GridSpacingY = 100 }
            };
            var currentMonitor = new MonitorState("PRIMARY", 0, 0, 2560, 1440, true)
            { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 };
            var current = new DesktopSnapshot(
                new() { new("s0", "S0", 13, 2), new("s1", "S1", 88, 100) },
                new() { currentMonitor }, 48, 0x4) { GridSpacingX = 75, GridSpacingY = 98 };
            var result = CollectionProjection.Project(
                CollectionProjection.FromSaved(saved),
                new Dictionary<string, MonitorState?> { ["saved-screen-0"] = currentMonitor },
                current, (75, 98));
            Require(result.VisibleTargets.Single(i => i.Id == "col33") is { X: 2488, Y: 1276 },
                "2560 宽桌面的第 34 列（X=2488）被错误拦截。");
        });
        test("projection-slightly-off-edge-saved-icon-clamped-into-owner-screen", () =>
        {
            var saved = new SavedLayout
            {
                Id = Guid.NewGuid().ToString("N"), Name = "贴边微越界", CreatedAt = DateTimeOffset.Now,
                Snapshot = new(new() { new("edge-icon", "贴边项目", -3, 120) },
                    new() { new("PRIMARY", 0, 0, 2560, 1440, true) }, 48, 0)
            };
            var preset = CollectionProjection.FromSaved(saved);
            Require(preset.Screens.Single().Icons.Single() is { Id: "edge-icon", X: 0, Y: 120 },
                "贴边微越界图标未归入所属屏幕并钳位到屏内边界。");
        });
        test("collect-undo-does-not-cross-undone-or-unfinished-to-older-operation", () =>
        {
            using var f = new Fixture();
            var op1 = f.Engine.Execute(f.Prepare());
            string secondExtra = Path.Combine(f.Root, "extra-second.txt");
            File.WriteAllText(secondExtra, "second batch");
            f.Desktop.SetPosition(secondExtra, 410, 10);
            var plan2 = f.Engine.Prepare("第二次收纳", f.Desktop.Capture(),
                new[] { new DesktopIcon(f.Primary, "primary", 310, 210) },
                new[] { new DesktopIcon(secondExtra, "extra-second", 0, 0) }, "外屏收纳二");
            var op2 = f.Engine.Execute(plan2);
            Require(f.Engine.GetLatestUndoSummary()?.FolderPath == op2.FolderPath, "未命中最新一次收纳操作。");

            f.Engine.UndoLatest();
            Require(!f.Engine.CanUndo && f.Engine.GetLatestUndoSummary() is null,
                "撤回最近一次操作后，不应跨过 undone 记录指向更早的第一次收纳。");
            Reject(() => f.Engine.UndoLatest(), "已经撤回");
            Require(File.Exists(Path.Combine(op1.FolderPath, "extra.txt")), "二次误触撤回动到了更早的历史收纳文件夹。");
        });
        test("collect-resume-rollback-recovers-interrupted-operation-idempotently", () =>
        {
            using var f = new Fixture();
            // First complete an older operation to ensure unfinished Op #2 also blocks undoing Op #1.
            var older = f.Engine.Execute(f.Prepare());

            string itemA = Path.Combine(f.Root, "interrupted-a.txt");
            string itemB = Path.Combine(f.Root, "interrupted-b.txt");
            string transient = Path.Combine(f.Root, "transient-download.tmp");
            File.WriteAllText(itemA, "alpha");
            File.WriteAllText(itemB, "beta");
            File.WriteAllText(transient, "temporary");
            f.Desktop.SetPosition(itemA, 110, 110);
            f.Desktop.SetPosition(itemB, 210, 110);
            f.Desktop.SetPosition(transient, 310, 110);

            var plan = f.Engine.Prepare("模拟中断收纳", f.Desktop.Capture(),
                new[] { new DesktopIcon(f.Primary, "primary", 410, 210) },
                new[] { new DesktopIcon(itemA, "interrupted-a", 0, 0), new DesktopIcon(itemB, "interrupted-b", 0, 0) },
                "中断收纳夹");

            // Simulate crash mid-move: itemA already moved into FolderPath, itemB still on Desktop, transient deleted externally.
            Directory.CreateDirectory(plan.OperationDirectory);
            Directory.CreateDirectory(plan.FolderPath);
            File.Move(itemA, plan.Moves[0].Destination);
            plan.Moves[0].Moved = true;
            plan.Stage = "moving";
            plan.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(1);
            LayoutStore.AtomicWriteText(Path.Combine(plan.OperationDirectory, "operation.json"),
                JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            File.Delete(transient);
            f.Desktop.SetPosition(f.Primary, 510, 510);
            f.Engine.InvalidateCache();

            Require(!f.Engine.CanUndo, "存在更新的未完结操作时不应允许跨过去撤回旧操作。");
            var unfinished = f.Engine.FindUnfinishedOperations();
            Require(unfinished.Count == 1 && unfinished[0].Id == plan.Id && unfinished[0].Stage == "moving",
                "未发现中断的收纳操作记录。");

            var resumed = f.Engine.ResumeRollback(plan.Id);
            Require(resumed.Collected == 1 && File.ReadAllText(itemA) == "alpha" && File.ReadAllText(itemB) == "beta",
                "续跑回滚未完整恢复已移动项目。");
            Require(!Directory.Exists(plan.FolderPath), "续跑回滚后未清理空收纳文件夹。");
            Require(f.Desktop.PositionOf(f.Primary) == (310, 210) && f.Desktop.PositionOf(itemA) == (110, 110),
                "桌面临时文件消失时，续跑回滚未按交集恢复在场图标原位置。");
            Require(f.Engine.FindUnfinishedOperations().Count == 0, "完成回滚后仍残留未完结警告。");
            Require(File.Exists(Path.Combine(older.FolderPath, "extra.txt")), "续跑回滚误动了更早的已完成收纳。");

            // Calling ResumeRollback a second time on already rolled-back record must be idempotent.
            var idempotent = f.Engine.ResumeRollback(plan.Id);
            Require(idempotent.Collected == 0 && File.ReadAllText(itemA) == "alpha", "重复调用 ResumeRollback 不幂等。");
        });
        test("collect-dismiss-unfinished-marks-acknowledged", () =>
        {
            using var f = new Fixture();
            var plan = f.Prepare();
            Directory.CreateDirectory(plan.OperationDirectory);
            plan.Stage = "rollback-needs-attention";
            plan.Error = "simulated manual check needed";
            LayoutStore.AtomicWriteText(Path.Combine(plan.OperationDirectory, "operation.json"),
                JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            f.Engine.InvalidateCache();

            Require(f.Engine.FindUnfinishedOperations().Single().Id == plan.Id, "未列出需关注的操作。");
            f.Engine.DismissUnfinishedOperation(plan.Id);
            Require(f.Engine.FindUnfinishedOperations().Count == 0 && !f.Engine.CanUndo, "忽略未完结操作后未清除警告或误开启撤回。");
        });
        test("collect-undo-grid-mismatch-blocked-in-preflight-before-moving-files", () =>
        {
            using var f = new Fixture();
            // Keep monitor topology stable when toggling SnapToGrid later so grid preflight (not topology check) triggers:
            f.Desktop.CustomMonitors = new() { new("TEST-SCREEN", 0, 0, 2560, 1440, true) };
            // Complete collection when SnapToGrid is OFF and Primary was at off-grid (10, 10), size 48:
            f.Desktop.IconSize = 48;
            var done = f.Engine.Execute(f.Prepare());

            // User later enables SnapToGrid (75x98) with two aligned icons establishing phase (13, 2):
            string alignedA = Path.Combine(f.Root, "aligned-a.txt");
            string alignedB = Path.Combine(f.Root, "aligned-b.txt");
            File.WriteAllText(alignedA, "a");
            File.WriteAllText(alignedB, "b");
            f.Desktop.SnapToGrid = true;
            f.Desktop.SetPosition(alignedA, 13, 2);
            f.Desktop.SetPosition(alignedB, 88, 100);
            f.Desktop.SetPosition(f.Primary, 163, 198);
            f.Desktop.SetPosition(f.Unrelated, 238, 296);
            f.Desktop.SetPosition(done.FolderPath, 313, 394);

            Reject(() => f.Engine.UndoLatest(), "网格");
            Require(!File.Exists(f.Extra) && File.ReadAllText(Path.Combine(done.FolderPath, "extra.txt")) == "collect me",
                "撤回网格不兼容未在移动文件前被预检拦截。");
            Require(f.Engine.CanUndo && f.Engine.FindUnfinishedOperations().Count == 0,
                "撤回预检拦截后不应破坏 completed 状态。");
        });
        test("collect-undo-partial-mode-preserves-unrelated-icon-rearrangement", () =>
        {
            using var f = new Fixture();
            f.Engine.Execute(f.Prepare());
            // User manually rearranges Unrelated icon after collection:
            f.Desktop.SetPosition(f.Unrelated, 610, 410);
            f.Engine.UndoLatest(restoreAllDesktopIcons: false);
            Require(f.Desktop.PositionOf(f.Primary) == (10, 10) && f.Desktop.PositionOf(f.Extra) == (110, 10),
                "局部撤回未恢复本次受影响图标的位置。");
            Require(f.Desktop.PositionOf(f.Unrelated) == (610, 410),
                "默认局部撤回覆盖了用户后来对无关图标的位置调整。");
        });
        test("collect-excludes-vault-data-directory-and-honors-cancellation", () =>
        {
            using var f = new Fixture();
            string dataInsideDesktop = Path.Combine(f.Root, "VaultDataInDesktop");
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", dataInsideDesktop);
            var localStore = new LayoutStore();
            File.WriteAllText(Path.Combine(dataInsideDesktop, "marker.txt"), "internal store");
            f.Desktop.SetPosition(dataInsideDesktop, 510, 10);
            var localEngine = new OffscreenCollectionEngine(localStore, f.Desktop, f.Root);

            var plan = localEngine.Prepare("排除自身数据目录", f.Desktop.Capture(), f.Targets,
                new[] { new DesktopIcon(dataInsideDesktop, "VaultDataInDesktop", 0, 0), new DesktopIcon(f.Extra, "extra", 0, 0) },
                "安全收纳");
            Require(plan.Moves.Single().Source == f.Extra && plan.SkippedIcons.Any(s => s.Id == dataInsideDesktop),
                "位于桌面下的软件自身数据目录未被排除出收纳移动列表。");

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool canceled = false;
            try
            {
                localEngine.Prepare("已取消预览", f.Desktop.Capture(), f.Targets,
                    new[] { new DesktopIcon(f.Extra, "extra", 0, 0) }, "取消收纳", cancellationToken: cts.Token);
            }
            catch (OperationCanceledException) { canceled = true; }
            Require(canceled, "Prepare 未响应 CancellationToken 取消请求。");
        });
        test("collect-prepare-rejects-full-screen-before-moving-files-and-fake-preflight-checks-bounds", () =>
        {
            using var f = new Fixture();
            // Shrink working area so Primary's target occupies the only 100x100 cell -> no free cell for FolderPath:
            f.Desktop.CustomMonitors = new()
            {
                new("TINY", 0, 0, 400, 300, true) { WorkX = 0, WorkY = 0, WorkWidth = 100, WorkHeight = 100 }
            };
            f.Desktop.SetPosition(f.Primary, 10, 10);
            f.Desktop.SetPosition(f.Extra, 110, 10);
            f.Desktop.SetPosition(f.Unrelated, 210, 10);
            Reject(() => f.Engine.Prepare("满屏无空位", f.Desktop.Capture(),
                new[] { new DesktopIcon(f.Primary, "primary", 10, 10) },
                new[] { new DesktopIcon(f.Extra, "extra", 0, 0) }, "无空位收纳"), "空闲的桌面网格");
            Require(File.Exists(f.Extra), "满屏无空位应在 Prepare 阶段拦截且不移动文件。");

            // Non-snap FakeDesktop verifyOnly also rejects far-offscreen targets:
            Reject(() => f.Desktop.Restore(f.Desktop.Capture() with
            {
                Icons = new() { new(f.Primary, "primary", 5000, 5000) }
            }, verifyOnly: true), "显示区域之外");
        });
        test("collect-dismissing-older-unfinished-preserves-newer-completed-undo-and-cross-instance-cache", () =>
        {
            using var f = new Fixture();
            var observerEngine = new OffscreenCollectionEngine(f.Store, f.Desktop, f.Root);
            Require(!observerEngine.CanUndo, "初始不应有可撤回项。");

            // Older unfinished operation C (CreatedAt 10 minutes earlier):
            var olderUnfinished = f.Prepare();
            olderUnfinished.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
            olderUnfinished.Stage = "rollback-needs-attention";
            olderUnfinished.Error = "older unfinished op";
            Directory.CreateDirectory(olderUnfinished.OperationDirectory);
            LayoutStore.AtomicWriteText(Path.Combine(olderUnfinished.OperationDirectory, "operation.json"),
                JsonSerializer.Serialize(olderUnfinished, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));

            // Newer operation A starts as "prepared" while observerEngine reads cache, then completes via another instance:
            var newerPlan = f.Prepare();
            Directory.CreateDirectory(newerPlan.OperationDirectory);
            LayoutStore.AtomicWriteText(Path.Combine(newerPlan.OperationDirectory, "operation.json"),
                JsonSerializer.Serialize(newerPlan, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            Require(!observerEngine.CanUndo, "prepared 阶段不应提前暴露可撤回状态。");

            var newerResult = f.Engine.Execute(newerPlan);
            // Observer instance must automatically detect both new directory creation and prepared->completed journal update:
            Require(observerEngine.CanUndo && observerEngine.GetLatestUndoSummary()?.FolderPath == newerResult.FolderPath,
                "跨引擎实例缓存未感知新建或状态变更的操作目录。");

            // Dismissing the older unfinished operation C refreshes C.UpdatedAt to now,
            // which must NOT block undoing the newer completed operation A:
            f.Engine.DismissUnfinishedOperation(olderUnfinished.Id);
            Require(f.Engine.FindUnfinishedOperations().Count == 0, "旧未完结操作忽略后仍残留在待处理列表。");
            var summary = f.Engine.GetLatestUndoSummary();
            Require(summary is not null && summary.FolderPath == newerResult.FolderPath,
                "忽略更早的失败记录后，GetLatestUndoSummary 不应因 UpdatedAt 刷新而丢失更新的已完成收纳。");
            f.Engine.UndoLatest();
            Require(File.Exists(f.Extra) && !Directory.Exists(newerResult.FolderPath), "忽略旧异常记录后未能正常撤回更新的收纳。");
        });
        test("collect-dismiss-corrupt-journal-preserves-corrupt-backup-file", () =>
        {
            using var f = new Fixture();
            string corruptId = Guid.NewGuid().ToString("N");
            string opDir = Path.Combine(f.Store.RootPath, "collection-operations", corruptId);
            Directory.CreateDirectory(opDir);
            const string rawBrokenJson = "{broken-journal: \"preserve-my-original-evidence\"}";
            File.WriteAllText(Path.Combine(opDir, "operation.json"), rawBrokenJson);

            var pending = f.Engine.FindUnfinishedOperations();
            Require(pending.Count == 1 && pending[0].Id == corruptId && pending[0].Stage == "corrupt-operation-journal",
                "损坏的 operation.json 未被识别为待处理记录。");

            f.Engine.DismissUnfinishedOperation(corruptId);
            var backups = Directory.GetFiles(opDir, "operation.corrupt-*.json");
            Require(backups.Length == 1 && File.ReadAllText(backups[0]) == rawBrokenJson,
                "忽略损坏清单时未原样备份保存 operation.corrupt-*.json。");
            Require(f.Engine.FindUnfinishedOperations().Count == 0, "忽略损坏清单后仍重复告警。");
        });
        test("collect-resume-rollback-default-partial-preserves-unrelated-icon-moves", () =>
        {
            using var f = new Fixture();
            var plan = f.Prepare();
            Directory.CreateDirectory(plan.OperationDirectory);
            Directory.CreateDirectory(plan.FolderPath);
            File.Move(f.Extra, plan.Moves[0].Destination);
            plan.Moves[0].Moved = true;
            plan.Stage = "moving";
            LayoutStore.AtomicWriteText(Path.Combine(plan.OperationDirectory, "operation.json"),
                JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            f.Desktop.SetPosition(f.Primary, 500, 500);
            // User moved Unrelated icon after the interrupted operation:
            f.Desktop.SetPosition(f.Unrelated, 650, 450);

            f.Engine.ResumeRollback(plan.Id);
            Require(File.Exists(f.Extra) && !Directory.Exists(plan.FolderPath), "ResumeRollback 未移回文件或清理空目录。");
            Require(f.Desktop.PositionOf(f.Primary) == (10, 10) && f.Desktop.PositionOf(f.Extra) == (110, 10),
                "ResumeRollback 未恢复受影响项目的位置。");
            Require(f.Desktop.PositionOf(f.Unrelated) == (650, 450),
                "默认 ResumeRollback 覆盖了中断后用户对无关图标的位置调整。");
        });
    }

    private static SavedLayout RegressionSaved(bool structuredSpacing, string? note = null)
    {
        var icons = Enumerable.Range(0, 133).Select(i => new DesktopIcon($"reg-primary-{i:D3}", $"主屏{i}", 13 + i % 10 * 75, 2 + i / 10 * 100)).ToList();
        icons.AddRange(Enumerable.Range(0, 14).Select(i => new DesktopIcon($"reg-secondary-{i:D3}", $"副屏{i}", 13 + (19 + i) * 75, -1080 + 2 + 9 * 100)));
        return new SavedLayout
        {
            Id = Guid.NewGuid().ToString("N"), Name = "100像素原双屏", CreatedAt = DateTimeOffset.Now, Notes = note,
            Snapshot = new(icons, new() { new("OLD-P", 0, 0, 2560, 1440, true), new("OLD-S", 0, -1080, 2560, 1080, false) }, 48, 0x4)
            { GridSpacingX = structuredSpacing ? 75 : 0, GridSpacingY = structuredSpacing ? 100 : 0 }
        };
    }
    private static DesktopSnapshot RegressionCurrent(bool snapToGrid) => new(new()
    {
        new("reg-primary-000", "A", 13, 2), new("reg-primary-001", "B", 88, 2), new("reg-primary-010", "C", 13, 100)
    }, new() { new("CURRENT", 0, 0, 2560, 1440, true) }, 48, snapToGrid ? 0x4u : 0u) { GridSpacingX = 75, GridSpacingY = 98 };
    private static CollectionProjectionResult ProjectRegression(CollectionPreset source, DesktopSnapshot current) => CollectionProjection.Project(source,
        new Dictionary<string, MonitorState?> { ["saved-screen-0"] = current.Monitors[0], ["saved-screen-1"] = null }, current, (75, 98), Work(current));

    private static SavedLayout SampleSaved() => new()
    {
        Name = "上下双屏", Id = Guid.NewGuid().ToString("N"), CreatedAt = DateTimeOffset.Now,
        Snapshot = new(new() { new("primary-id", "主屏", 100, 200), new("secondary-id", "副屏", 200, -800) },
            new() { new("P", 0, 0, 2560, 1440, true), new("S", 0, -1080, 2560, 1080, false) }, 48, 0)
    };
    private static DesktopSnapshot SingleSnapshot() => new(new(), new() { new("CURRENT", 0, 0, 2560, 1440, true) }, 48, 0);
    private static DesktopSnapshot GridSnapshot() => new(new() { new("sample-a", "A", 13, 2), new("sample-b", "B", 113, 102) }, new() { new("GRID", 0, 0, 400, 300, true) }, 48, 0);
    private static CollectionPreset GridPreset() => new("网格预设", 0, new()
    {
        new("g0", "当前网格", 400, 300, 0, true, new() { new("grid-visible", "当前屏幕", 3, 2) }, true, 4, 3),
        new("g1", "未接网格", 100, 100, 0, false, new() { new("grid-offscreen", "未接屏幕", 0, 0) }, true, 1, 1)
    });
    private static Dictionary<string, Rectangle> Work(DesktopSnapshot snapshot) =>
        snapshot.Monitors.ToDictionary(m => m.Device, m => m.GetEffectiveWorkArea());
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static void Reject(Action action, string? expectedMessageFragment = null)
    {
        try { action(); }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException or ArgumentException)
        {
            if (!string.IsNullOrEmpty(expectedMessageFragment)
                && !exception.Message.Contains(expectedMessageFragment, StringComparison.OrdinalIgnoreCase))
                throw new Exception($"异常消息未包含预期内容“{expectedMessageFragment}”，实际为：{exception.Message}");
            return;
        }
        throw new Exception("不安全输入未被拒绝。");
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string? previousHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        public string Workspace { get; }
        public string Root { get; }
        public string Primary => Path.Combine(Root, "primary.txt");
        public string Extra => Path.Combine(Root, "extra.txt");
        public string Unrelated => Path.Combine(Root, "unrelated.txt");
        public LayoutStore Store { get; }
        public FakeDesktop Desktop { get; }
        public OffscreenCollectionEngine Engine { get; }
        public List<DesktopIcon> Targets => new() { new(Primary, "primary", 310, 210) };

        public Fixture()
        {
            Workspace = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-collection-test-" + Guid.NewGuid().ToString("N"));
            Root = Path.Combine(Workspace, "Desktop");
            Directory.CreateDirectory(Root);
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", Path.Combine(Workspace, "data"));
            Store = new LayoutStore();
            File.WriteAllText(Primary, "primary content");
            File.WriteAllText(Extra, "collect me");
            File.WriteAllText(Unrelated, "keep outside preset");
            Desktop = new FakeDesktop(Root);
            Desktop.SetPosition(Primary, 10, 10);
            Desktop.SetPosition(Extra, 110, 10);
            Desktop.SetPosition(Unrelated, 210, 10);
            Engine = new OffscreenCollectionEngine(Store, Desktop, Root);
        }

        public CollectionPlan Prepare() =>
            Engine.Prepare("离线双屏预设", Desktop.Capture(), Targets, new[] { new DesktopIcon(Extra, "extra", 0, 0) }, "外屏收纳");

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", previousHome);
            try { if (Directory.Exists(Workspace)) Directory.Delete(Workspace, recursive: true); }
            catch (Exception) { /* Best-effort cleanup of isolated test directory. */ }
        }
    }

    private sealed class FakeDesktop : ICollectionDesktop
    {
        private readonly string root;
        private readonly Dictionary<string, (int X, int Y)> positions = new(StringComparer.OrdinalIgnoreCase);
        public List<DesktopIcon> VirtualIcons { get; } = new();
        public List<MonitorState>? CustomMonitors { get; set; }
        public bool FailNextPositioning { get; set; }
        public bool SnapToGrid { get; set; }
        public bool AutoArrange { get; set; }
        public int IconSize { get; set; } = 32;

        public FakeDesktop(string root) => this.root = root;
        public void SetPosition(string id, int x, int y) => positions[id] = (x, y);
        public (int X, int Y) PositionOf(string id) => positions[id];

        private List<MonitorState> ActiveMonitors => CustomMonitors ?? new List<MonitorState>
        {
            SnapToGrid ? new("TEST-SCREEN", 0, 0, 2560, 1440, true) : new("TEST-SCREEN", 0, 0, 2000, 1200, true)
        };

        public DesktopSnapshot Capture()
        {
            int effectiveSize = SnapToGrid ? 48 : IconSize;
            var spacing = GetGridSpacing();
            var icons = Directory.EnumerateFileSystemEntries(root).Order(StringComparer.OrdinalIgnoreCase).Select((path, index) =>
            {
                if (!positions.TryGetValue(path, out var p))
                {
                    p = SnapToGrid ? (13 + index % 8 * 75, 2 + index / 8 * 98) : (1010 + index % 8 * 100, 1010);
                    positions[path] = p;
                }
                return new DesktopIcon(path, Path.GetFileName(path), p.X, p.Y);
            }).Concat(VirtualIcons).ToList();
            return new(icons, ActiveMonitors, effectiveSize, (AutoArrange ? 0x1u : 0u) | (SnapToGrid ? 0x4u : 0u))
            {
                GridSpacingX = spacing.X,
                GridSpacingY = spacing.Y
            };
        }

        public RestoreResult Restore(DesktopSnapshot snapshot, bool verifyOnly, bool skipOffscreen = false)
        {
            if (AutoArrange)
                throw new InvalidOperationException("桌面已启用“自动排列图标”。");
            var current = Capture();
            if (snapshot.IconSize > 0 && snapshot.IconSize != current.IconSize)
                throw new InvalidOperationException($"当前图标大小为 {current.IconSize}，保存时为 {snapshot.IconSize}。");

            var actual = current.Icons.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
            var validTargets = new List<DesktopIcon>();
            int missing = 0, skipped = 0;
            foreach (var icon in snapshot.Icons)
            {
                if (!actual.ContainsKey(icon.Id)) { missing++; continue; }
                if (!NativeDesktop.IsWithinMonitorBounds(icon.X, icon.Y, current.Monitors, current.IconSize))
                {
                    skipped++;
                    continue;
                }
                validTargets.Add(icon);
            }
            if (!skipOffscreen && skipped > 0)
                throw new InvalidOperationException($"此布局有 {skipped} 个图标位于当前显示区域之外，已取消恢复。");
            if (validTargets.Count == 0)
                return new(0, 0, missing, skipped, "no matched targets");

            if (SnapToGrid)
            {
                var currentPoints = current.Icons.ToDictionary(i => i.Id, i => new Point(i.X, i.Y), StringComparer.OrdinalIgnoreCase);
                var targetPairs = validTargets.Select(i => (i.Id, new Point(i.X, i.Y))).ToArray();
                NativeDesktop.ValidateGridTargets(currentPoints, targetPairs, current.Monitors, GetGridSpacing());
            }

            if (verifyOnly)
            {
                int alreadyAtTarget = validTargets.Count(i => actual[i.Id].X == i.X && actual[i.Id].Y == i.Y);
                return new(validTargets.Count, alreadyAtTarget, missing, skipped, "fake preflight");
            }

            bool fail = FailNextPositioning;
            FailNextPositioning = false;
            foreach (var target in (fail ? validTargets.Take(1) : validTargets))
            {
                positions[target.Id] = SnapToGrid
                    ? (13 + (int)Math.Round((target.X - 13) / 75d) * 75, 2 + (int)Math.Round((target.Y - 2) / 98d) * 98)
                    : (target.X, target.Y);
            }
            int positioned = SnapToGrid
                ? validTargets.Count(i => positions[i.Id] == (i.X, i.Y))
                : fail ? Math.Min(1, validTargets.Count - 1) : validTargets.Count;
            return new(validTargets.Count, positioned, missing, skipped, fail ? "injected partial positioning failure" : "fake success");
        }

        public (int X, int Y) GetGridSpacing() => SnapToGrid ? (75, 98) : (100, 100);
        public IReadOnlyList<Rectangle> GetWorkingAreas() => ActiveMonitors.Select(m => m.GetEffectiveWorkArea()).ToArray();
    }
}
