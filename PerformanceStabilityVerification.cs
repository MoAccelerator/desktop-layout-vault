using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>
/// 100% offline regression and stress suite for v1.5.1 stability and low-idle-CPU architecture:
/// zero 250ms polling, zero enumeration before due, zero-enum activation fast path (incl. Pass-3 restart protection & same-title multi-instance),
/// unchanged-rect NO-OP, single-enumeration ScanAll, Ghost/CoreWindow hard exclusions, lightweight foreground snap watcher + Layer 1 cache sync,
/// full P/Invoke prelink (incl. nested classes), real RescueMessageSink async PostMessageW/Dispose, BackgroundAtomicWriter concurrency & error isolation,
/// truly-visible FitLastColumn stress, off-screen/minimized secondary monitor bounds safety, and hung/UIPI cooldowns.
/// </summary>
internal static class PerformanceStabilityVerification
{
    private const long WsVisible = 0x10000000L;
    private const nint StandardStyle = unchecked((nint)(WsVisible | WindowRescueEvaluator.WsCaption | WindowRescueEvaluator.WsThickFrame));

    public static void Run(Action<string, Action> test)
    {
        var dualMonitors = new List<MonitorState>
        {
            new("DISPLAY1", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 },
            new("DISPLAY2", 0, -1080, 2560, 1080, false, 96) { WorkX = 0, WorkY = -1080, WorkWidth = 2560, WorkHeight = 1040 }
        };

        // 1. Staged commits MUST NOT enumerate monitors/windows before earliest deadline is due.
        test("perf-staged-commit-zero-enumerate-before-due", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(120, 100, 1320, 860);
                var moved = new WinRect(420, 220, 1620, 980);
                fake.Windows[(nint)0x9001] = MakeWindow(0x9001, 9101, "chrome", "Chrome_WidgetWin_1", "首页 - Chrome", orig);

                Require(controller.PositionGuard.CaptureCurrentBaseline("初始") == 1, "应记录 1 个基线窗口。");

                fake.Windows[(nint)0x9001] = fake.Windows[(nint)0x9001] with { WindowRect = moved, NormalRect = moved, ExtendedFrameRect = moved };
                fake.SimulateMoveSizeEnd((nint)0x9001);
                Require(controller.PositionGuard.StagedCount == 1, "拖动结束后应暂存 1 条变更。");

                fake.ResetCounters();
                for (int i = 0; i < 5; i++)
                {
                    setNow(getNow() + TimeSpan.FromMilliseconds(200));
                    int committedEarly = controller.PositionGuard.ProcessStagedCommits();
                    Require(committedEarly == 0, "未到期不应提交暂存窗口。");
                }
                Require(fake.EnumerateCallCount == 0, $"未到期绝不应枚举全桌面，实际枚举次数={fake.EnumerateCallCount}。");
                Require(fake.InspectCallCount == 0, $"未到期绝不应单窗检测，实际检测次数={fake.InspectCallCount}。");

                // Advance past the 1500ms MoveSizeEnd delay -> commit succeeds.
                setNow(getNow() + TimeSpan.FromMilliseconds(600));
                int committed = controller.PositionGuard.ProcessStagedCommits();
                Require(committed == 1, $"到期后应提交 1 个窗口，实际 {committed}。");
                Require(controller.PositionGuard.StagedCount == 0, "提交后暂存区应清空。");
                controller.PositionGuard.ScanDrift(stageUntracked: false);
                Require(controller.PositionGuard.DriftedCount == 0, "提交新坐标后不应再报告漂移。");
            });
        });

        // 2. Unchanged-rect NO-OP fast path & cancelling stale staged move when moved back to baseline.
        test("perf-location-change-unchanged-rect-noop", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(140, 120, 1240, 820);
                var moved = new WinRect(380, 260, 1480, 960);
                fake.Windows[(nint)0x9002] = MakeWindow(0x9002, 9102, "Code", "Chrome_WidgetWin_1", "editor - VS Code", orig);

                Require(controller.PositionGuard.CaptureCurrentBaseline("初始") == 1, "应捕获基线。");

                fake.SimulateMoveSizeEnd((nint)0x9002);
                fake.SimulateLocationChanged((nint)0x9002);
                Require(controller.PositionGuard.StagedCount == 0, "与基线坐标一致时不应入暂存队列。");

                fake.Windows[(nint)0x9002] = fake.Windows[(nint)0x9002] with { WindowRect = moved, NormalRect = moved, ExtendedFrameRect = moved };
                fake.SimulateMoveSizeEnd((nint)0x9002);
                Require(controller.PositionGuard.StagedCount == 1, "移离基线后应入暂存队列。");

                fake.Windows[(nint)0x9002] = fake.Windows[(nint)0x9002] with { WindowRect = orig, NormalRect = orig, ExtendedFrameRect = orig };
                fake.SimulateMoveSizeEnd((nint)0x9002);
                Require(controller.PositionGuard.StagedCount == 0, "移回基线后应立即取消过期暂存项。");
            });
        });

        // 3. OnWindowActivated zero full-desktop-enumeration fast path (Pass-1 hit, Pass-2 restarted, and brand-new window).
        test("perf-window-activated-fastpath-zero-enumerate", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var chromeRect = new WinRect(100, 100, 1300, 860);
                var notepadRect = new WinRect(1400, 120, 2200, 780);
                fake.Windows[(nint)0x9003] = MakeWindow(0x9003, 9103, "chrome", "Chrome_WidgetWin_1", "主窗口 - Chrome", chromeRect);
                fake.Windows[(nint)0x9004] = MakeWindow(0x9004, 9104, "notepad", "Notepad", "工作记录.txt", notepadRect);
                Require(controller.PositionGuard.CaptureCurrentBaseline("初始") == 2, "应捕获 2 个基线窗口。");

                // Case A: Pass-1 hit -> 0 enumerations, single InspectWindow shared by Layer 1 + Layer 2, 0 staged.
                fake.ResetCounters();
                fake.SimulateWindowActivated((nint)0x9003, "foreground");
                Require(fake.EnumerateCallCount == 0, $"Pass-1 命中激活不应枚举全桌面，实际={fake.EnumerateCallCount}。");
                Require(fake.InspectCallCount == 1, $"Layer 1 与 Layer 2 应共享单次 InspectWindow，实际={fake.InspectCallCount}。");
                Require(controller.PositionGuard.StagedCount == 0, "已记忆窗口激活不应入暂存。");

                // Case B: Restarted known window matching Pass-2 (dead handle, same proc+class+title) -> 0 enumerations, 0 staged.
                fake.Windows.Remove((nint)0x9004);
                var driftedNotepad = new WinRect(1400, 460, 2200, 1120);
                fake.Windows[(nint)0x9014] = MakeWindow(0x9014, 9204, "notepad", "Notepad", "工作记录.txt", driftedNotepad);
                fake.ResetCounters();
                fake.SimulateWindowActivated((nint)0x9014, "foreground");
                Require(fake.EnumerateCallCount == 0, $"Pass-2 重启已知窗激活不应枚举全桌面，实际={fake.EnumerateCallCount}。");
                Require(controller.PositionGuard.StagedCount == 0, "重启已知窗不应借激活覆盖原漂移基线。");

                // Case C: Brand-new untracked window -> 0 enumerations, staged for 5.0s quiet reconciliation.
                fake.Windows[(nint)0x9015] = MakeWindow(0x9015, 9205, "Code", "Chrome_WidgetWin_1", "新建工程 - VS Code", new WinRect(180, -960, 1980, -100));
                fake.ResetCounters();
                fake.SimulateWindowActivated((nint)0x9015, "foreground");
                Require(fake.EnumerateCallCount == 0, $"新窗口激活不应枚举全桌面，实际={fake.EnumerateCallCount}。");
                Require(fake.InspectCallCount == 1, $"新窗口激活应仅执行 1 次 InspectWindow，实际={fake.InspectCallCount}。");
                Require(controller.PositionGuard.StagedCount == 1, "全新可见窗口激活后应暂存待 5s 提交。");
            });
        });

        // 4. ScanAll performs a single desktop enumeration shared across Layer 1 & Layer 2.
        test("perf-scan-all-single-enumeration", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                fake.Windows[(nint)0x9021] = MakeWindow(0x9021, 9121, "chrome", "Chrome_WidgetWin_1", "Chrome", new WinRect(80, 80, 1280, 840));
                fake.Windows[(nint)0x9022] = MakeWindow(0x9022, 9122, "QQ", "TXGuiFoundation", "QQ", new WinRect(1360, 100, 2260, 880));
                fake.Windows[(nint)0x9023] = MakeWindow(0x9023, 9123, "Code", "Chrome_WidgetWin_1", "VS Code", new WinRect(120, -980, 1800, -80));
                controller.PositionGuard.CaptureCurrentBaseline("初始");

                fake.ResetCounters();
                controller.ScanAll(updateCache: true);
                Require(fake.EnumerateCallCount == 1, $"ScanAll 应仅枚举 1 次顶层窗口，实际={fake.EnumerateCallCount}。");
                Require(controller.LastEvaluations.Count == 3, "Layer 1 应评估全部 3 个窗口。");
                Require(controller.PositionGuard.LastEvaluations.Count == 3, "Layer 2 应复用同一快照评估全部 3 个窗口。");
            });
        });

        // 5. DWM Ghost / UWP CoreWindow / shell host processes excluded in BOTH Layer 1 and Layer 2
        //    without mutating WindowRescueSettings.CreateDefaultIgnoredClasses().
        test("perf-ghost-and-shell-corewindow-excluded-both-layers", () =>
        {
            List<string> defaultClasses = WindowRescueSettings.CreateDefaultIgnoredClasses();
            Require(!defaultClasses.Contains("Ghost", StringComparer.OrdinalIgnoreCase), "不应改动默认可编辑 IgnoredClasses（Ghost 应为内置硬排除）。");
            Require(!defaultClasses.Contains("Windows.UI.Core.CoreWindow", StringComparer.OrdinalIgnoreCase), "不应改动默认可编辑 IgnoredClasses（CoreWindow 应为内置硬排除）。");

            var settings = new WindowRescueSettings();
            var rect = new WinRect(100, 100, 1100, 760);
            var samples = new[]
            {
                MakeWindow(0x9101, 101, "chrome", "Ghost", "无响应 - Chrome", rect),
                MakeWindow(0x9102, 102, "SearchHost", "Windows.UI.Core.CoreWindow", "搜索", rect),
                MakeWindow(0x9103, 103, "ShellExperienceHost", "Xaml_WindowedPopupClass", "系统浮层", rect),
                MakeWindow(0x9104, 104, "ApplicationFrameHost", "ApplicationFrameInputSinkWindow", "UWP Sink", rect),
                MakeWindow(0x9105, 105, "StartMenuExperienceHost", "CustomHostWnd", "开始菜单", rect),
                MakeWindow(0x9106, 106, "TextInputHost", "CustomHostWnd", "输入体验", rect)
            };

            foreach (WindowInspectInfo sample in samples)
            {
                bool eligible = WindowRescueEvaluator.IsEligibleWindow(sample, settings, dualMonitors, out _);
                bool trackable = WindowPositionEvaluator.IsPositionTrackable(sample, settings, dualMonitors, out _);
                Require(!eligible, $"Layer 1 未硬排除 {sample.ProcessName}/{sample.ClassName}。");
                Require(!trackable, $"Layer 2 未硬排除 {sample.ProcessName}/{sample.ClassName}。");
            }
        });

        // 6. Lightweight foreground poll detects Win+Arrow snap without EVENT_OBJECT_LOCATIONCHANGE hook.
        test("perf-foreground-poll-detects-snap-without-location-hook", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(120, 100, 1320, 900);
                var snapped = new WinRect(1280, 0, 2560, 1400);
                fake.Windows[(nint)0x9030] = MakeWindow(0x9030, 9130, "Code", "Chrome_WidgetWin_1", "DesktopLayoutVault", orig);
                Require(controller.PositionGuard.CaptureCurrentBaseline("初始") == 1, "应捕获基线。");

                fake.ForegroundHandle = (nint)0x9030;
                fake.ResetCounters();

                Require(!controller.PositionGuard.PollForegroundWindowChange(), "首次观察前台窗口不应触发变更。");
                Require(fake.ForegroundProbeCallCount == 1 && fake.InspectCallCount == 0 && fake.EnumerateCallCount == 0,
                    "首次观察前台窗口应零 InspectWindow / 零枚举。");

                Require(!controller.PositionGuard.PollForegroundWindowChange(), "坐标未变不应触发变更。");
                Require(fake.InspectCallCount == 0 && fake.EnumerateCallCount == 0, "坐标未变应保持零 InspectWindow 与零枚举。");

                fake.Windows[(nint)0x9030] = fake.Windows[(nint)0x9030] with { WindowRect = snapped, NormalRect = snapped, ExtendedFrameRect = snapped };
                Require(controller.PositionGuard.PollForegroundWindowChange(), "Win+方向键吸附后应检出前台坐标变化。");
                Require(fake.InspectCallCount == 1 && fake.EnumerateCallCount == 0, "检出变化后应仅单窗 Inspect 一次且零枚举。");
                Require(controller.PositionGuard.StagedCount == 1, "吸附变化应暂存待 5s 静默提交。");

                setNow(getNow() + TimeSpan.FromMilliseconds(5100));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1, "静默期满应提交吸附新位置。");
                controller.PositionGuard.ScanDrift(stageUntracked: false);
                Require(controller.PositionGuard.DriftedCount == 0, "提交吸附基线后应已对齐。");
            });
        });

        // 7. Win32 P/Invoke PrelinkAll across top-level AND nested classes (covers every DllImport in the codebase).
        test("perf-win32-pinvoke-prelink-all-v151", () =>
        {
            Type[] roots =
            [
                typeof(Win32WindowSystem),
                typeof(NativeDesktop),
                typeof(UiTheme),
                typeof(DarkComboBox),
                typeof(WindowRescuePanel)
            ];
            foreach (Type root in roots)
            {
                Marshal.PrelinkAll(root);
                foreach (Type nested in root.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (!nested.IsGenericTypeDefinition)
                        Marshal.PrelinkAll(nested);
                }
            }
        });

        // 8. BackgroundAtomicWriter coalesces rapid bursts and flushes deterministically with zero leftover .tmp files.
        test("perf-background-atomic-writer-coalesce-and-flush", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-writer-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var writer = new BackgroundAtomicWriter();
                string fileA = Path.Combine(dir, "positions.json");
                string fileB = Path.Combine(dir, "runtime-status.json");
                for (int i = 0; i < 25; i++)
                    writer.EnqueueText(fileA, $"payload-{i}");
                for (int i = 0; i < 5; i++)
                    writer.EnqueueText(fileB, $"status-{i}");

                bool flushed = writer.FlushAll(TimeSpan.FromSeconds(5));
                Require(flushed, "FlushAll 应在超时前完成全部待写通道。");
                Require(File.ReadAllText(fileA) == "payload-24", $"文件 A 应保留最新内容，实际={File.ReadAllText(fileA)}。");
                Require(File.ReadAllText(fileB) == "status-4", $"文件 B 应保留最新内容，实际={File.ReadAllText(fileB)}。");
                int writesA = writer.GetCompletedWriteCount(fileA);
                Require(writesA >= 1 && writesA <= 25, $"文件 A 实际落盘次数异常：{writesA}。");
                Require(!Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories).Any(), "不应遗留 .tmp 临时文件。");
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch { }
            }
        });

        // 9. Truly-visible off-screen transparent Form stress test: actually executes UiTheme.FitLastColumn & lazy sub-tab rebuilds
        //    without ever stealing foreground focus or flashing pixels on the live desktop.
        test("perf-tray-show-hide-refresh-stress-no-hang", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                for (int i = 0; i < 10; i++)
                {
                    nint h = (nint)(0x9500 + i);
                    var r = new WinRect(80 + i * 35, 80 + i * 24, 980 + i * 35, 680 + i * 24);
                    fake.Windows[h] = MakeWindow(h, 9500 + i, $"app{i}", "Chrome_WidgetWin_1", $"测试窗口 #{i}", r);
                }
                fake.Windows[(nint)0x95FF] = MakeWindow(0x95FF, 9599, "Weixin", "WeChatMainWndForPC", "微信", new WinRect(-32000, -32000, -30880, -31240));
                controller.PositionGuard.CaptureCurrentBaseline("压测基线");
                controller.PositionGuard.SaveCurrentAsPreset("压测预设");
                for (int i = 0; i < 5; i++)
                {
                    nint h = (nint)(0x9500 + i);
                    var w = fake.Windows[h];
                    var drifted = new WinRect(w.WindowRect.Left, w.WindowRect.Top + 260, w.WindowRect.Right, w.WindowRect.Bottom + 260);
                    fake.Windows[h] = w with { WindowRect = drifted, NormalRect = drifted, ExtendedFrameRect = drifted };
                }
                controller.ScanAll(updateCache: true);

                using var host = new SilentOffscreenTestForm
                {
                    Size = new Size(1240, 840)
                };
                using var panel = new WindowRescuePanel(
                    controller,
                    _ => true,
                    _ => true,
                    _ => { },
                    () => null);
                host.Controls.Add(panel);
                host.Show();
                host.PerformLayout();

                ListView? driftLv = FindFirstListView(panel);
                Require(driftLv is not null && driftLv.Visible && driftLv.IsHandleCreated, "离屏透明宿主窗应使 ListView 处于真实 Visible+HandleCreated 状态以验证 FitLastColumn。");

                // Force an oversized last column width and verify FitLastColumn genuinely runs and shrinks/fits it.
                driftLv!.Columns[^1].Width = 2400;
                UiTheme.FitLastColumn(driftLv);
                Require(driftLv.Columns[^1].Width < 2000, $"FitLastColumn 未实际执行列宽重算，当前列宽={driftLv.Columns[^1].Width}。");

                var sw = Stopwatch.StartNew();
                for (int cycle = 0; cycle < 30; cycle++)
                {
                    host.Hide();
                    panel.SelectSubTab(cycle % 4);
                    host.Show();
                    panel.RefreshFromController();
                    panel.SelectSubTab((cycle + 1) % 4);
                    panel.SelectSubTab((cycle + 2) % 4);
                }
                sw.Stop();
                host.Hide();
                Require(sw.ElapsedMilliseconds < 3000, $"30 轮真实可见态显隐与子标签刷新耗时过长：{sw.ElapsedMilliseconds}ms。");
            });
        });

        // 10. Hung window (15s cooldown) and UIPI access denied (60s cooldown) remain non-blocking across Layer 1 & Layer 2.
        test("perf-hung-window-and-uipi-cooldown-nonblocking", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var deadRect = new WinRect(-32000, -32000, -30880, -31240);
                fake.Windows[(nint)0x9601] = MakeWindow(0x9601, 9601, "Weixin", "WeChatMainWndForPC", "微信", deadRect);
                fake.HungHandles.Add((nint)0x9601);

                var origA = new WinRect(120, 100, 1120, 760);
                var origB = new WinRect(1200, 120, 2200, 780);
                fake.Windows[(nint)0x9602] = MakeWindow(0x9602, 9602, "chrome", "Chrome_WidgetWin_1", "挂起测试", origA);
                fake.Windows[(nint)0x9603] = MakeWindow(0x9603, 9603, "regedit", "RegEdit_RegEdit", "提权测试", origB);
                Require(controller.PositionGuard.CaptureCurrentBaseline("初始") == 2, "应捕获 2 个正常窗口。");

                var driftA = new WinRect(120, 420, 1120, 1080);
                var driftB = new WinRect(1200, 420, 2200, 1080);
                fake.Windows[(nint)0x9602] = fake.Windows[(nint)0x9602] with { WindowRect = driftA, NormalRect = driftA, ExtendedFrameRect = driftA };
                fake.Windows[(nint)0x9603] = fake.Windows[(nint)0x9603] with { WindowRect = driftB, NormalRect = driftB, ExtendedFrameRect = driftB };
                fake.HungHandles.Add((nint)0x9602);
                fake.AccessDeniedHandles.Add((nint)0x9603);

                var sw = Stopwatch.StartNew();
                var (r1, d1) = controller.RescueAndRestoreAll("自动巡检", userInitiated: false, suppressToast: true);
                sw.Stop();
                Require(sw.ElapsedMilliseconds < 500, $"无响应与提权窗口处理不应阻塞，耗时={sw.ElapsedMilliseconds}ms。");
                Require(r1.Failed >= 1 && r1.Rescued == 0, $"Layer 1 应跳过无响应窗口并记录未完成，实际 Failed={r1.Failed}, Rescued={r1.Rescued}。");
                Require(d1.Failed == 1 && d1.AccessDenied == 1, $"Layer 2 应报告 Hung(Failed)=1 且 AccessDenied=1，实际 Failed={d1.Failed}, Denied={d1.AccessDenied}。");
                Require(controller.History.Count(h => h.Outcome == WindowRescueOutcome.HungWindow) >= 2,
                    "Layer 1 与 Layer 2 均应在历史日志中明确记录 HungWindow。");
                int restoreCallsAfterFirst = fake.RestoreCalls.Count;

                setNow(getNow() + TimeSpan.FromSeconds(5));
                var (r2, d2) = controller.RescueAndRestoreAll("自动巡检-冷却中", userInitiated: false, suppressToast: true);
                Require(r2.SkippedCooldown >= 1, $"Layer 1 挂起窗口在 15s 冷却期内应跳过，实际 SkippedCooldown={r2.SkippedCooldown}。");
                Require(d2.Failed == 0 && d2.AccessDenied == 0 && d2.SkippedCooldown >= 2,
                    $"Layer 2 冷却期内应直接跳过，实际 Failed={d2.Failed}, Denied={d2.AccessDenied}, Cooldown={d2.SkippedCooldown}。");
                Require(fake.RestoreCalls.Count == restoreCallsAfterFirst, "冷却期内不应再次调用底层 RestoreWindowPlacement。");

                fake.HungHandles.Remove((nint)0x9602);
                setNow(getNow() + TimeSpan.FromSeconds(16));
                var (_, d3) = controller.RescueAndRestoreAll("自动巡检-挂起恢复", userInitiated: false, suppressToast: true);
                Require(d3.Restored == 1 && d3.SkippedCooldown >= 1, $"15s 后挂起窗应恢复归位而提权窗仍在冷却，实际 Restored={d3.Restored}, Cooldown={d3.SkippedCooldown}。");
                Require(fake.Windows[(nint)0x9602].WindowRect == origA, "恢复响应的窗口应被精准归位。");

                setNow(getNow() + TimeSpan.FromSeconds(45));
                var (_, d4) = controller.RescueAndRestoreAll("自动巡检-提权冷却到期", userInitiated: false, suppressToast: true);
                Require(d4.AccessDenied == 1, $"60s 冷却到期后应重新探测提权窗口，实际 Denied={d4.AccessDenied}。");
            });
        });

        // 11. OnWindowActivated Pass-3 restarted window with changed title NEVER overwrites baseline,
        //     AND second alive same-title multi-instance window DOES get onboarded cleanly.
        test("perf-on-window-activated-pass3-restart-and-same-title-multi", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                // Part A: Single tracked window restarted with DIFFERENT title at drifted coordinates -> baseline preserved!
                var origSingle = new WinRect(100, 100, 1200, 800);
                var driftedRestart = new WinRect(100, 480, 1200, 1180);
                fake.Windows[(nint)0x9701] = MakeWindow(0x9701, 9701, "QQ", "TXGuiFoundation", "好友聊天 - A", origSingle);
                Require(controller.PositionGuard.CaptureCurrentBaseline("初始A") == 1, "应捕获 1 个基线窗口。");

                fake.Windows.Remove((nint)0x9701); // old handle dead
                fake.Windows[(nint)0x9702] = MakeWindow(0x9702, 9702, "QQ", "TXGuiFoundation", "群消息 - B", driftedRestart);
                fake.ResetCounters();
                fake.SimulateWindowActivated((nint)0x9702, "foreground");
                Require(fake.EnumerateCallCount == 0, "Pass-3 重启窗激活不应触发全桌面枚举。");
                Require(controller.PositionGuard.StagedCount == 0, "单实例重启换标题窗不应经激活入暂存队列。");

                // Even if ScanDrift(stageUntracked: true) runs, OnlyIfUntracked protects original baseline.
                controller.PositionGuard.ScanDrift(stageUntracked: true);
                setNow(getNow() + TimeSpan.FromSeconds(6));
                controller.PositionGuard.ProcessStagedCommits();
                controller.PositionGuard.ScanDrift(stageUntracked: false);
                Require(controller.PositionGuard.DriftedCount == 1, "重启换标题漂移窗的原基线绝不能被 5s 静默提交覆盖。");

                // Part B: Alive tracked Chrome #1 + newly opened Chrome #2 with IDENTICAL title -> #2 is onboarded!
                var chrome1Rect = new WinRect(60, 80, 1060, 780);
                var chrome2Rect = new WinRect(1120, 80, 2120, 780);
                fake.Windows.Clear();
                fake.Windows[(nint)0x9711] = MakeWindow(0x9711, 9711, "chrome", "Chrome_WidgetWin_1", "新标签页 - Google Chrome", chrome1Rect);
                Require(controller.PositionGuard.CaptureCurrentBaseline("初始B") == 1, "应捕获 Chrome #1。");

                fake.Windows[(nint)0x9712] = MakeWindow(0x9712, 9711, "chrome", "Chrome_WidgetWin_1", "新标签页 - Google Chrome", chrome2Rect);
                fake.ResetCounters();
                fake.SimulateWindowActivated((nint)0x9712, "foreground");
                Require(fake.EnumerateCallCount == 0, "同标题多开新窗激活不应枚举全桌面。");
                Require(controller.PositionGuard.StagedCount == 1, "原窗仍存活时，新开同标题多窗应正常入暂存队列。");

                setNow(getNow() + TimeSpan.FromSeconds(6));
                int committed = controller.PositionGuard.ProcessStagedCommits();
                Require(committed == 1 && controller.PositionGuard.TrackedCount == 2,
                    $"同标题多开新窗到期后应独立入库为第 2 项，实际 committed={committed}, tracked={controller.PositionGuard.TrackedCount}。");
            });
        });

        // 12. PollForegroundWindowChange syncs Layer 1 validRectCache with zero duplicate InspectWindow.
        test("perf-foreground-poll-updates-layer1-valid-rect-cache", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(100, 100, 1200, 860);
                var snapped = new WinRect(1280, 0, 2560, 1400);
                fake.Windows[(nint)0x9720] = MakeWindow(0x9720, 9720, "chrome", "Chrome_WidgetWin_1", "Chrome", orig);
                controller.ScanAll(updateCache: true);
                Require(controller.GetCachedValidRect((nint)0x9720) == orig, "初始扫描后 Layer 1 缓存应为原矩形。");

                fake.ForegroundHandle = (nint)0x9720;
                Require(!controller.PositionGuard.PollForegroundWindowChange(), "首次观测不应触发变更。");

                fake.Windows[(nint)0x9720] = fake.Windows[(nint)0x9720] with { WindowRect = snapped, NormalRect = snapped, ExtendedFrameRect = snapped };
                fake.ResetCounters();
                Require(controller.PositionGuard.PollForegroundWindowChange(), "吸附后轮询应返回 true。");
                Require(fake.InspectCallCount == 1, $"轮询同步双层应仅执行 1 次 InspectWindow，实际={fake.InspectCallCount}。");
                Require(controller.GetCachedValidRect((nint)0x9720) == snapped, "轮询检出吸附后应同步更新 Layer 1 validRectCache。");
            });
        });

        // 13. Real hidden RescueMessageSink PostMessageW async queue dispatch, exception isolation, and early Dispose cleanup.
        test("perf-rescue-message-sink-async-postmessage-and-dispose", () =>
        {
            int executed = 0;
            int afterDisposeExecuted = 0;
            using (var sink = new Win32WindowSystem.RescueMessageSink(_ => { }, () => { }, () => { }))
            {
                Require(sink.Handle != IntPtr.Zero, "隐藏消息窗口句柄应成功创建。");
                for (int i = 0; i < 20; i++)
                {
                    int idx = i;
                    sink.EnqueueDispatch(() =>
                    {
                        Interlocked.Increment(ref executed);
                        if (idx == 5) throw new InvalidOperationException("simulated handler error");
                    });
                }

                var sw = Stopwatch.StartNew();
                while (Volatile.Read(ref executed) < 20 && sw.ElapsedMilliseconds < 2000)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                Require(Volatile.Read(ref executed) == 20, $"PostMessageW 异步派发应执行全部 20 项（含异常隔离），实际={executed}。");

                for (int i = 0; i < 10; i++)
                    sink.EnqueueDispatch(() => Interlocked.Increment(ref afterDisposeExecuted));
                sink.Dispose();
                Application.DoEvents();
            }
            Require(Volatile.Read(ref afterDisposeExecuted) == 0, "Dispose 后不得继续执行残余异步队列回调。");
        });

        // 14. BackgroundAtomicWriter multi-threaded concurrency, error isolation, and multi-pass FlushAll.
        test("perf-background-atomic-writer-multithread-and-error-isolation", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-writer-mt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var writer = new BackgroundAtomicWriter();
                string targetFile = Path.Combine(dir, "concurrent.json");
                string badPathAsDir = Path.Combine(dir, "occupied-dir");
                Directory.CreateDirectory(badPathAsDir);

                int errorCount = 0;
                writer.EnqueueText(badPathAsDir, "will-fail", _ => Interlocked.Increment(ref errorCount));

                Task[] workers = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
                {
                    for (int i = 0; i < 15; i++)
                        writer.EnqueueText(targetFile, $"thread-{t}-seq-{i}");
                })).ToArray();
                Task.WaitAll(workers);

                bool flushed = writer.FlushAll(TimeSpan.FromSeconds(5));
                Require(flushed, "多线程并发入队与异常通道并存时 FlushAll 仍应及时返回 true。");
                Require(File.Exists(targetFile) && File.ReadAllText(targetFile).StartsWith("thread-", StringComparison.Ordinal),
                    "并发写入目标文件内容应完整有效。");
                Require(Volatile.Read(ref errorCount) == 1, $"异常路径应触发 1 次 onError 回调且不阻塞其他通道，实际={errorCount}。");
                Require(!Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories).Any(), "不应遗留 .tmp 文件。");
            }
            finally
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
                catch { }
            }
        });

        // 15. Secondary negative-coordinate monitor bounds preservation & dynamic stageCommitTimer scheduling (enableTimers: true).
        test("perf-secondary-bounds-preservation-and-dynamic-stage-timer", () =>
        {
            var areas = new List<Rectangle>
            {
                new(0, 0, 2560, 1400),
                new(0, -1080, 2560, 1040)
            };
            var primary = areas[0];
            var minSize = new Size(1080, 740);

            // Normal / RestoreBounds on negative-Y secondary monitor -> preserved (null adjustment).
            var secondaryWindow = new Rectangle(120, -980, 1240, 840);
            Require(MainForm.ComputeSafeVisibleBounds(secondaryWindow, minSize, areas, primary) is null,
                "位于负坐标副屏的窗口（含最小化前的 RestoreBounds）应保留原副屏位置。");

            // Truly off-screen after monitor disconnect -> centered inside primary working area.
            var disconnectedWindow = new Rectangle(3200, 120, 1240, 840);
            Rectangle? recentered = MainForm.ComputeSafeVisibleBounds(disconnectedWindow, minSize, areas, primary);
            Require(recentered is { } r && primary.Contains(r), "断屏离屏窗口应纠偏回主屏工作区内。");

            // Dynamic exact-deadline stageCommitTimer (enableTimers: true): clamps to remaining delay and stops when empty.
            string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            string tempDir = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-timer-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempDir);
            try
            {
                var store = new LayoutStore();
                var fake = new FakeWindowSystem { Monitors = dualMonitors.ToList() };
                DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.FromHours(8));
                using var controller = new WindowRescueController(store, fake, () => now, enableTimers: true);
                controller.ApplySettings(new WindowRescueSettings { Enabled = true, Hotkey = "" }, applyHooksAndHotkey: true, new WindowPositionGuardSettings { Enabled = true });

                var orig = new WinRect(100, 100, 1100, 800);
                var moved = new WinRect(300, 200, 1300, 900);
                fake.Windows[(nint)0x9801] = MakeWindow(0x9801, 9801, "chrome", "Chrome_WidgetWin_1", "TimerTest", orig);
                controller.PositionGuard.CaptureCurrentBaseline("初始");
                Require(!controller.PositionGuard.StageCommitTimerEnabled, "无暂存项时动态定时器必须停止（零 250ms 轮询）。");

                fake.Windows[(nint)0x9801] = fake.Windows[(nint)0x9801] with { WindowRect = moved, NormalRect = moved, ExtendedFrameRect = moved };
                fake.SimulateMoveSizeEnd((nint)0x9801);
                Require(controller.PositionGuard.StageCommitTimerEnabled, "暂存拖动后应启动精确到期定时器。");
                Require(controller.PositionGuard.StageCommitTimerInterval >= 1400 && controller.PositionGuard.StageCommitTimerInterval <= 1600,
                    $"MoveSizeEnd 定时应精确设为 ~1500ms（非 250ms 轮询），实际={controller.PositionGuard.StageCommitTimerInterval}ms。");

                now += TimeSpan.FromMilliseconds(1600);
                Require(controller.PositionGuard.ProcessStagedCommits() == 1, "到期后应提交暂存项。");
                Require(!controller.PositionGuard.StageCommitTimerEnabled, "暂存区清空后定时器必须自动停止。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
                catch { }
            }
        });
    }

    private sealed class SilentOffscreenTestForm : Form
    {
        public SilentOffscreenTestForm()
        {
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-20000, -20000);
            Opacity = 0;
        }

        protected override bool ShowWithoutActivation => true;
    }

    private static ListView? FindFirstListView(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is ListView lv && lv.Visible) return lv;
            if (FindFirstListView(child) is { } found) return found;
        }
        return null;
    }

    private static void WithIsolatedController(
        List<MonitorState> monitors,
        Action<LayoutStore, FakeWindowSystem, WindowRescueController, Func<DateTimeOffset>, Action<DateTimeOffset>> body)
    {
        string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        string tempDir = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-perf-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempDir);
        try
        {
            var store = new LayoutStore();
            var fake = new FakeWindowSystem { Monitors = monitors.ToList() };
            DateTimeOffset now = new(2026, 12, 3, 12, 0, 0, TimeSpan.FromHours(8));
            using var controller = new WindowRescueController(store, fake, () => now, enableTimers: false);
            var rescue = new WindowRescueSettings { Enabled = true, ShowRescueNotifications = false, Hotkey = "" };
            var guard = new WindowPositionGuardSettings { Enabled = true };
            controller.ApplySettings(rescue, applyHooksAndHotkey: true, guard);
            body(store, fake, controller, () => now, next => now = next);
            Require(store.FlushAsyncWrites(TimeSpan.FromSeconds(3)), "异步写入器应在测试退出前完成刷盘。");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private static WindowInspectInfo MakeWindow(nint handle, int pid, string proc, string cls, string title, WinRect rect) =>
        new(
            Handle: handle,
            ProcessId: pid,
            ProcessName: proc,
            ClassName: cls,
            Title: title,
            WindowRect: rect,
            NormalRect: rect,
            ExtendedFrameRect: rect,
            Style: StandardStyle,
            ExStyle: 0,
            ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true,
            IsIconic: false,
            IsZoomed: false,
            IsCloaked: false,
            HasOwner: false,
            IsChild: false,
            IsOwnProcess: false,
            RestoreToMaximized: false);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
