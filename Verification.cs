using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopLayoutVault;

/// <summary>Offline checks only: never captures, restores, exports registry keys, or changes the live desktop.</summary>
internal static class Verification
{
    public static int Run()
    {
        string? previousHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        string workspace = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-tests-" + Guid.NewGuid().ToString("N"));
        string data = Path.Combine(workspace, "data");
        string reportPath = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_TEST_REPORT")
            ?? Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-self-test-result.json");
        var startedAt = DateTimeOffset.UtcNow;
        var results = new List<CheckResult>();

        void Test(string name, Action check)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                check();
                results.Add(new CheckResult(name, true, null, stopwatch.ElapsedMilliseconds));
                Console.WriteLine("PASS " + name);
            }
            catch (Exception exception)
            {
                results.Add(new CheckResult(name, false, exception.ToString(), stopwatch.ElapsedMilliseconds));
                Console.WriteLine("FAIL " + name + ": " + exception.Message);
            }
        }

        try
        {
            Directory.CreateDirectory(workspace);
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", data);
            var store = new LayoutStore();
            var monitors = new List<MonitorState>
            {
                new("DISPLAY1", 0, 0, 1920, 1080, true),
                new("DISPLAY2", -1280, -100, 1280, 720, false)
            };
            var snapshot = new DesktopSnapshot(new()
            {
                new("::{example-virtual-item}", "测试系统图标", 12, 34),
                new("C:\\Example\\测试快捷方式.lnk", "测试快捷方式", -1200, -25)
            }, monitors, 32, 0);

            SavedLayout? saved = null;
            SavedLayout? imported = null;
            string exportPath = Path.Combine(workspace, "export.json");
            string topology = LayoutStore.TopologyKey(monitors);

            Test("isolated-data-directory", () => Require(store.RootPath == Path.GetFullPath(data), "未使用独立测试目录。"));
            Test("chinese-profile-roundtrip-and-trim", () =>
            {
                saved = store.Save(" 测试双屏 ", snapshot);
                Require(saved.Name == "测试双屏" && store.LoadAll().Count == 1, "中文保存或读取失败。");
            });
            Test("physical-coordinates-including-negative-origins", () =>
            {
                var read = store.LoadAll().Single().Snapshot;
                Require(read.Icons.SequenceEqual(snapshot.Icons) && read.Monitors.SequenceEqual(monitors), "坐标或屏幕边界发生变化。");
            });
            Test("rename-persists", () =>
            {
                store.Rename(saved!.Id, "新名称");
                Require(store.LoadAll().Single().Name == "新名称", "重命名没有保存。");
            });
            Test("export-import-independent-identity", () =>
            {
                store.Export(store.LoadAll().Single(), exportPath);
                imported = store.Import(exportPath);
                Require(imported.Id != saved!.Id && imported.CreatedAt == saved.CreatedAt && imported.Kind == "manual"
                    && store.LoadAll().Count == 2, "导入覆盖原布局或改变保存时间。");
            });
            Test("path-traversal-rejected", () => RejectData(() => store.Delete("..\\outside")));
            Test("duplicate-icon-identities-rejected", () => RejectData(() => store.Save("无效", snapshot with
            {
                Icons = new() { snapshot.Icons[0], snapshot.Icons[0] }
            })));
            Test("null-icon-list-rejected", () => RejectData(() => store.Save("无效", snapshot with { Icons = null! })));
            Test("null-monitor-record-rejected", () => RejectData(() => store.Save("无效", snapshot with { Monitors = new() { null! } })));
            Test("missing-primary-monitor-rejected", () => RejectData(() => store.Save("无效", snapshot with
            {
                Monitors = new() { monitors[0] with { Primary = false } }
            })));
            Test("invalid-icon-size-rejected", () => RejectData(() => store.Save("无效", snapshot with { IconSize = -1 })));
            Test("invalid-monitor-scale-rejected", () => RejectData(() => store.Save("无效", snapshot with
            {
                Monitors = new() { monitors[0] with { Dpi = 0 } }
            })));
            Test("automatic-retention-protects-manual-initial-and-undo", () =>
            {
                store.Save("首次", snapshot, "initial");
                store.Save("恢复前", snapshot, "before-restore");
                for (int i = 0; i < 33; i++) store.Save("自动" + i, snapshot, "automatic");
                var layouts = store.LoadAll();
                Require(layouts.Count(s => s.Kind == "automatic") == 30 && layouts.Count(s => s.Kind != "automatic") == 4,
                    "自动备份数量错误或误删受保护布局。");
            });
            Test("topology-stable-across-device-index-and-enumeration-order", () =>
            {
                var reordered = monitors.AsEnumerable().Reverse().Select(m => m with { Device = "REASSIGNED" }).ToList();
                Require(topology == LayoutStore.TopologyKey(reordered) && NativeDesktop.TopologyMatches(monitors, reordered),
                    "设备编号或枚举顺序改变了屏幕组合。");
            });
            Test("topology-detects-resolution-position-primary-scale-and-count", () =>
            {
                var alternatives = new[]
                {
                    new List<MonitorState> { monitors[0] with { Width = 1600 }, monitors[1] },
                    new List<MonitorState> { monitors[0], monitors[1] with { X = -1279 } },
                    new List<MonitorState> { monitors[0] with { Primary = false }, monitors[1] with { Primary = true } },
                    new List<MonitorState> { monitors[0] with { Dpi = 120 }, monitors[1] },
                    new List<MonitorState> { monitors[0] }
                };
                Require(alternatives.All(other => topology != LayoutStore.TopologyKey(other)
                    && !NativeDesktop.TopologyMatches(monitors, other)), "屏幕组合变化未被识别。");
            });
            Test("monitor-boundaries-and-negative-origin-hit-testing", () =>
            {
                Require(NativeDesktop.IsOnMonitor(-1280, -100, monitors)
                    && NativeDesktop.IsOnMonitor(1919, 1079, monitors)
                    && !NativeDesktop.IsOnMonitor(1920, 1079, monitors)
                    && !NativeDesktop.IsOnMonitor(-1281, -100, monitors)
                    && !NativeDesktop.IsOnMonitor(-10, 800, monitors), "显示器边界或屏幕间空白区域判断错误。");
            });
            Test("settings-roundtrip", () =>
            {
                var settings = new StoreSettings { AutoRestore = true };
                settings.PreferredLayouts[topology] = saved!.Id;
                store.SaveSettings(settings);
                var read = store.LoadSettings();
                Require(read.AutoRestore && read.AutoBackup && read.PreferredLayouts[topology] == saved.Id, "设置保存失败。");
            });
            Test("corrupt-profile-preserved-with-visible-warning", () =>
            {
                string corruptPath = Path.Combine(data, "layouts", Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(corruptPath, "null");
                Require(store.LoadAll().Count == 34 && store.Warnings.Count > 0 && File.ReadAllText(corruptPath) == "null",
                    "损坏文件未被安全跳过并保留。");
            });
            Test("invalid-settings-disable-automatic-restore-and-preserve-file", () =>
            {
                string settingsPath = Path.Combine(data, "settings.json");
                const string invalid = "{\"preferredLayouts\":null}";
                int previousWarnings = store.Warnings.Count;
                File.WriteAllText(settingsPath, invalid);
                Require(!store.LoadSettings().AutoRestore && store.Warnings.Count > previousWarnings
                    && File.ReadAllText(settingsPath) == invalid, "损坏设置没有禁用自动恢复或原文件被修改。");
            });
            Test("future-format-version-rejected", () =>
            {
                var json = JsonNode.Parse(File.ReadAllText(exportPath))!;
                json["formatVersion"] = 999;
                string unsupported = Path.Combine(workspace, "unsupported.json");
                File.WriteAllText(unsupported, json.ToJsonString());
                RejectData(() => store.Import(unsupported));
            });
            Test("oversized-import-rejected-before-deserialization", () =>
            {
                string oversized = Path.Combine(workspace, "oversized.json");
                using (var file = new FileStream(oversized, FileMode.CreateNew)) file.SetLength(16 * 1024 * 1024 + 1);
                RejectData(() => store.Import(oversized));
            });
            Test("export-cannot-overwrite-store-data", () =>
            {
                try { store.Export(saved!, Path.Combine(data, "overwrite.json")); }
                catch (InvalidOperationException) { return; }
                throw new Exception("不应允许导出到内部数据目录。");
            });
            Test("delete-affects-only-selected-profile", () =>
            {
                store.Delete(imported!.Id);
                var layouts = store.LoadAll();
                Require(layouts.Count == 33 && layouts.Any(s => s.Id == saved!.Id) && layouts.All(s => s.Id != imported.Id),
                    "删除影响了其他布局。");
            });
            Test("atomic-writes-leave-no-temporary-files", () =>
                Require(!Directory.EnumerateFiles(data, "*.tmp", SearchOption.AllDirectories).Any(), "存在未清理的临时写入文件。"));
            Test("historical-candidate-provenance-roundtrip", () =>
            {
                const string note = "来自 Windows 缓存；不能确认是断开双屏前的最后布局。\n屏幕几何为推断值，请核验后使用。";
                var candidate = store.Save("历史候选", snapshot, "historical-candidate", note);
                var read = store.LoadAll().Single(s => s.Id == candidate.Id);
                Require(read.Kind == "historical-candidate" && read.Notes == note, "历史候选来源或不确定性说明丢失。");
            });
            Test("historical-import-preserves-candidate-status-and-notes", () =>
            {
                var candidate = store.LoadAll().First(s => s.Kind == "historical-candidate");
                string candidateExport = Path.Combine(workspace, "historical-export.json");
                store.Export(candidate, candidateExport);
                var candidateImport = store.Import(candidateExport);
                Require(candidateImport.Id != candidate.Id && candidateImport.Kind == "historical-candidate"
                    && candidateImport.Notes == candidate.Notes, "导入将历史候选错误地标记为已确认手动布局。");
            });
            Test("unknown-provenance-kind-rejected", () =>
                RejectData(() => store.Save("无效来源", snapshot, "confirmed-by-unknown-source")));
            Test("provenance-notes-length-limit", () =>
                RejectData(() => store.Save("无效说明", snapshot, notes: new string('x', 2001))));
            Test("provenance-notes-null-character-rejected", () =>
                RejectData(() => store.Save("无效说明", snapshot, notes: "source\0hidden")));

            // Exercise the recovered-record reader with portable synthetic identities, never personal data.
            var gridDocument = JsonNode.Parse("""
                {"kind":"historical-grid-candidate","sourceSha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "recordIndex":8,"recordOffset":100,"recordEnd":200,"notYetAnAbsolutePixelSnapshot":true,
                "grids":[{"index":0,"columns":34,"rows":10,"icons":[{"id":"example-a","name":"A","column":1,"row":2},{"id":"example-b","name":"B","column":2,"row":2}]},
                {"index":1,"columns":34,"rows":14,"icons":[{"id":"example-c","name":"C","column":1,"row":1}]}]}
                """)!;
            byte[] GridBytes(JsonNode node) => System.Text.Encoding.UTF8.GetBytes(node.ToJsonString());
            Test("recovered-grid-valid-record", () => HistoricalRecovery.ValidateJson(GridBytes(gridDocument)));
            Test("recovered-grid-duplicate-cell-rejected", () =>
            {
                var invalid = gridDocument.DeepClone();
                invalid["grids"]![0]!["icons"]![1]!["column"] = 1;
                RejectData(() => HistoricalRecovery.ValidateJson(GridBytes(invalid)));
            });
            Test("recovered-grid-out-of-bounds-rejected", () =>
            {
                var invalid = gridDocument.DeepClone();
                invalid["grids"]![0]!["icons"]![0]!["row"] = 10;
                RejectData(() => HistoricalRecovery.ValidateJson(GridBytes(invalid)));
            });
            Test("recovered-grid-cross-screen-duplicate-id-rejected", () =>
            {
                var invalid = gridDocument.DeepClone();
                invalid["grids"]![1]!["icons"]![0]!["id"] = "example-a";
                RejectData(() => HistoricalRecovery.ValidateJson(GridBytes(invalid)));
            });
            Test("recovered-grid-invalid-json-rejected", () =>
                RejectData(() => HistoricalRecovery.ValidateJson(System.Text.Encoding.UTF8.GetBytes("{broken"))));
            Test("embedded-window-and-tray-icon", () =>
                Require(AppIcon.Shared.Width == 32 && AppIcon.Shared.Height == 32
                    && AppIcon.Tray.Width > 0 && AppIcon.Tray.Height > 0, "内嵌窗口或托盘图标不能正常解码。"));
            const string startupExample = @"C:\Example Folder\DesktopLayoutVault.exe";
            Test("startup-command-quotes-executable-path", () =>
                Require(AutoStart.BuildCommand(startupExample) == "\"" + startupExample + "\" --startup", "含空格的启动路径没有正确引用。"));
            Test("startup-command-case-insensitive-match", () =>
                Require(AutoStart.IsRegisteredFor(startupExample, " \"C:\\EXAMPLE FOLDER\\DesktopLayoutVault.exe\" --STARTUP "), "不能识别合法启动命令。"));
            Test("startup-command-other-program-rejected", () =>
                Require(!AutoStart.IsRegisteredFor(startupExample, "\"C:\\Elsewhere\\DesktopLayoutVault.exe\" --startup"), "错误路径被识别为已设置。"));
            Test("startup-command-unquoted-path-rejected", () =>
                Require(!AutoStart.IsRegisteredFor(startupExample, startupExample + " --startup"), "未引用的路径被错误接受。"));
            Test("startup-command-extra-arguments-rejected", () =>
                Require(!AutoStart.IsRegisteredFor(startupExample, AutoStart.BuildCommand(startupExample) + " --unknown"), "附加参数被错误接受。"));
            Test("startup-relative-target-rejected", () =>
            {
                bool rejected = false;
                try { AutoStart.BuildCommand("relative.exe"); } catch (ArgumentException) { rejected = true; }
                Require(rejected, "相对路径被错误接受。");
            });
            Test("startup-quote-injection-rejected", () =>
            {
                bool rejected = false;
                try { AutoStart.BuildCommand("C:\\Example\\bad\" --argument.exe"); } catch (ArgumentException) { rejected = true; }
                Require(rejected, "含引号的目标被错误接受。");
            });

            // v1.3.0 regressions: edge-touching bounds, pure grid target validation, workarea persistence,
            // clock-rollback resilience, preferred/unfinished pruning exemptions, and offline archive guard.
            Test("slightly-offscreen-edge-icon-bounds-and-owner-monitor", () =>
            {
                var dual = new List<MonitorState>
                {
                    new("PRIMARY", 0, 0, 2560, 1440, true, 96),
                    new("UPPER", 0, -1080, 2560, 1080, false, 96)
                };
                Require(!NativeDesktop.IsOnMonitor(-3, 120, dual), "严格命中不应接受负越界左上角。");
                Require(NativeDesktop.IsWithinMonitorBounds(-3, 120, dual, 48), "贴边微越界图标应被视为在屏幕有效范围内。");
                Require(!NativeDesktop.IsWithinMonitorBounds(-60, 120, dual, 48), "完全脱离屏幕的坐标不应被接受。");
                Require(NativeDesktop.FindOwnerMonitor(-3, 120, dual, 48)?.Device == "PRIMARY", "左边缘微越界未归属主屏。");
                Require(NativeDesktop.FindOwnerMonitor(40, -1085, dual, 48)?.Device == "UPPER", "上边缘微越界未归属上方副屏。");
                Require(NativeDesktop.FindOwnerMonitor(99999, 99999, dual, 48) is null, "远越界坐标不应匹配任何屏幕。");
            });
            Test("validate-grid-targets-requires-two-icon-strict-majority", () =>
            {
                var dual = new List<MonitorState>
                {
                    new("PRIMARY", 0, 0, 2560, 1440, true, 96),
                    new("SECONDARY", 0, -1080, 2560, 1080, false, 144)
                };
                // Secondary has only 1 observed icon: must not invent a grid phase from a lone icon.
                var lonePositions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase)
                {
                    ["lone-sec"] = new(19, -1077),
                    ["moving-sec"] = new(13, 2)
                };
                NativeDesktop.ValidateGridTargets(lonePositions,
                    new[] { ("moving-sec", new Point(131, -930)) }, dual, (75, 98));

                // Primary has 3 icons with strict majority phase (13, 2) on 75x98:
                var majorityPositions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase)
                {
                    ["p0"] = new(13, 2),
                    ["p1"] = new(88, 100),
                    ["p2"] = new(163, 198)
                };
                NativeDesktop.ValidateGridTargets(majorityPositions,
                    new[] { ("p2", new Point(238, 296)) }, dual, (75, 98));

                bool misalignedRejected = false;
                try
                {
                    NativeDesktop.ValidateGridTargets(majorityPositions,
                        new[] { ("p2", new Point(238, 302)) }, dual, (75, 98));
                }
                catch (InvalidOperationException) { misalignedRejected = true; }
                Require(misalignedRejected, "与严格多数相位冲突的目标坐标未被拒绝。");
            });
            Test("monitor-workarea-persistence-and-bounds-validation", () =>
            {
                string workStorePath = Path.Combine(workspace, "workarea-data");
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", workStorePath);
                try
                {
                    var workStore = new LayoutStore();
                    var withWork = new MonitorState("DISPLAY1", 0, 0, 2560, 1440, true, 96)
                    {
                        WorkX = 0, WorkY = 48, WorkWidth = 2560, WorkHeight = 1392
                    };
                    Require(withWork.HasWorkArea && withWork.GetEffectiveWorkArea() == new Rectangle(0, 48, 2560, 1392),
                        "显式工作区未生效。");
                    var legacy = new MonitorState("DISPLAY1", 0, 0, 2560, 1440, true, 96);
                    Require(!legacy.HasWorkArea && legacy.GetEffectiveWorkArea() == new Rectangle(0, 0, 2560, 1440),
                        "旧快照工作区回退不正确。");
                    var savedWithWork = workStore.Save("含工作区", new DesktopSnapshot(
                        new() { new("id-1", "项目", 13, 50) }, new() { withWork }, 48, 0x4)
                    { GridSpacingX = 75, GridSpacingY = 98 });
                    var reloaded = workStore.LoadAll().Single(s => s.Id == savedWithWork.Id).Snapshot.Monitors.Single();
                    Require(reloaded.HasWorkArea && reloaded.WorkY == 48 && reloaded.WorkHeight == 1392, "工作区持久化后丢失。");
                    RejectData(() => workStore.Save("越界工作区", new DesktopSnapshot(
                        new(), new() { withWork with { WorkHeight = 1500 } }, 48, 0)));
                }
                finally { Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", data); }
            });
            Test("clock-rollback-loads-saved-layout-with-warning-but-blocks-import", () =>
            {
                string clockData = Path.Combine(workspace, "clock-data");
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", clockData);
                try
                {
                    var clockStore = new LayoutStore();
                    var normal = clockStore.Save("正常时间", snapshot);
                    string layoutFile = Path.Combine(clockData, "layouts", normal.Id + ".json");
                    var node = JsonNode.Parse(File.ReadAllText(layoutFile))!;
                    node["createdAt"] = DateTimeOffset.UtcNow.AddDays(15).ToString("O");
                    File.WriteAllText(layoutFile, node.ToJsonString());

                    var loaded = clockStore.LoadAll();
                    Require(loaded.Count == 1 && loaded[0].Id == normal.Id && clockStore.Warnings.Count > 0,
                        "时钟回拨后既有本地布局被错误丢弃或未产生警告。");

                    string futureImport = Path.Combine(workspace, "future-import.json");
                    File.WriteAllText(futureImport, node.ToJsonString());
                    RejectData(() => clockStore.Import(futureImport));
                }
                finally { Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", data); }
            });
            Test("pruning-exempts-preferred-automatic-and-unfinished-before-restore", () =>
            {
                string pruneData = Path.Combine(workspace, "prune-data");
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", pruneData);
                try
                {
                    var pruneStore = new LayoutStore();
                    var preferredAuto = pruneStore.Save("默认自动备份", snapshot, "automatic");
                    var altMonitors = new List<MonitorState> { new("SINGLE", 0, 0, 2560, 1440, true, 96) };
                    var altSnapshot = new DesktopSnapshot(new() { new("id-a", "A", 10, 10) }, altMonitors, 48, 0);
                    var preferredBefore = pruneStore.Save("默认恢复前", altSnapshot, "before-restore");
                    var unfinishedBefore = pruneStore.Save("未完结收纳前", altSnapshot, "before-restore");

                    var settings = new StoreSettings();
                    settings.PreferredLayouts[topology] = preferredAuto.Id;
                    settings.PreferredLayouts[LayoutStore.TopologyKey(altMonitors)] = preferredBefore.Id;
                    pruneStore.SaveSettings(settings);

                    string unfinishedOpId = Guid.NewGuid().ToString("N");
                    string unfinishedDir = Path.Combine(pruneData, "collection-operations", unfinishedOpId);
                    Directory.CreateDirectory(unfinishedDir);
                    File.WriteAllText(Path.Combine(unfinishedDir, "operation.json"),
                        JsonSerializer.Serialize(new
                        {
                            id = unfinishedOpId,
                            stage = "moving",
                            beforeLayoutId = unfinishedBefore.Id
                        }));

                    for (int i = 0; i < 35; i++) pruneStore.Save("新自动" + i, snapshot, "automatic");
                    for (int i = 0; i < 45; i++) pruneStore.Save("新恢复前" + i, altSnapshot, "before-restore");

                    var remaining = pruneStore.LoadAll().ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
                    Require(remaining.ContainsKey(preferredAuto.Id), "被设为默认的自动备份被清理删除。");
                    Require(remaining.ContainsKey(preferredBefore.Id), "被设为默认的 before-restore 备份被清理删除。");
                    Require(remaining.ContainsKey(unfinishedBefore.Id), "未完结收纳引用的 beforeLayoutId 被清理删除。");
                    Require(remaining.Values.Count(s => s.Kind == "before-restore") <= 42, "未受保护的过多 before-restore 备份未被裁剪。");
                }
                finally { Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", data); }
            });
            Test("registry-archive-ignores-pending-and-incomplete-entries-offline", () =>
            {
                string archiveRoot = Path.Combine(workspace, "archive-data");
                string parent = Path.Combine(archiveRoot, "registry-archives");
                Directory.CreateDirectory(Path.Combine(parent, ".pending-20260101-000000-000-aaaaaaaa"));
                Directory.CreateDirectory(Path.Combine(parent, "initial-20260101-000000-000-bbbbbbbb")); // missing manifest.json
                string validInitial = Path.Combine(parent, "initial-20260102-000000-000-cccccccc");
                Directory.CreateDirectory(validInitial);
                File.WriteAllText(Path.Combine(validInitial, "manifest.json"), "{\"Version\":1}");

                string chosen = RegistryArchive.EnsureInitialArchive(archiveRoot);
                Require(Path.GetFullPath(chosen) == Path.GetFullPath(validInitial), "EnsureInitialArchive 未跳过残缺目录或未命中有效归档。");
            });
            Test("activity-log-append-creates-bounded-log", () =>
            {
                store.AppendActivityLog("test diagnostic entry");
                string logFile = Path.Combine(store.RootPath, "activity.log");
                Require(File.Exists(logFile) && File.ReadAllText(logFile).Contains("test diagnostic entry", StringComparison.Ordinal),
                    "AppendActivityLog 未写入日志。");
            });

            CollectionVerification.Run(Test);
            WindowRescueVerification.Run(Test);
            WindowPositionVerification.Run(Test);
            PerformanceStabilityVerification.Run(Test);
            ChromeUiVerification.Run(Test);
        }
        catch (Exception exception)
        {
            results.Add(new CheckResult("test-harness", false, exception.ToString(), 0));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", previousHome);
            try { if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true); }
            catch (Exception) { /* Best-effort temporary workspace cleanup. */ }
            UiTheme.ReleaseResources();
        }

        int failures = results.Count(result => !result.Passed);
        var report = new
        {
            Success = failures == 0,
            Total = results.Count,
            Passed = results.Count - failures,
            Failed = failures,
            StartedAt = startedAt,
            FinishedAt = DateTimeOffset.UtcNow,
            TestDirectory = Path.GetFileName(workspace),
            WorkspaceCleaned = !Directory.Exists(workspace),
            LiveDesktopModified = false,
            NativeTestWindowsNote = "LiveDesktopModified 仅指真实桌面图标与用户窗口。原生最大化测试只使用零不透明度的临时 WS_EX_NOACTIVATE 测试窗，不激活窗口，也不操作用户窗口。",
            Checks = results
        };
        try
        {
            reportPath = Path.GetFullPath(reportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
            File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"{report.Passed}/{report.Total} checks passed. Report: {reportPath}");
        }
        catch (Exception exception)
        {
            Console.WriteLine("Cannot write verification report: " + exception.Message);
            return 1;
        }
        return failures == 0 ? 0 : 1;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void RejectData(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("无效输入未被拒绝。");
    }

    private sealed record CheckResult(string Name, bool Passed, string? Error, long DurationMilliseconds);
}
