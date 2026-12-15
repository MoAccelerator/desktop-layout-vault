using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DesktopLayoutVault;

/// <summary>100% offline regression suite for v1.5.0 Window Drift Guard, Position/Size Memory, Presets and Undo.</summary>
internal static class WindowPositionVerification
{
    private const long WsVisible = 0x10000000L;
    private const nint StandardStyle = unchecked((nint)(WsVisible | WindowRescueEvaluator.WsCaption | WindowRescueEvaluator.WsThickFrame));
    private const nint FixedDialogStyle = unchecked((nint)(WsVisible | WindowRescueEvaluator.WsCaption));

    public static void Run(Action<string, Action> test)
    {
        var dualMonitors = new List<MonitorState>
        {
            new("DISPLAY1", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 },
            new("DISPLAY2", 0, -1080, 2560, 1080, false, 96) { WorkX = 0, WorkY = -1080, WorkWidth = 2560, WorkHeight = 1040 }
        };
        var singleMonitor = new List<MonitorState> { dualMonitors[0] };

        // 1. P/Invoke signature integrity check across all Win32WindowSystem declarations.
        test("pos-pinvoke-prelink-all-win32-window-system", () =>
        {
            Marshal.PrelinkAll(typeof(Win32WindowSystem));
        });

        // 2. Full sleep/disconnect -> single-screen -> wake/reconnect -> Chrome & QQ drifted +360px auto-restored.
        test("pos-sleep-wake-dual-monitor-chrome-qq-drift-auto-restored", () =>
        {
            WithIsolatedController(dualMonitors, (store, fake, controller, getNow, setNow) =>
            {
                var chromeOrig = new WinRect(80, 70, 1380, 920);
                var qqOrig = new WinRect(1420, 90, 2460, 960);
                var vscodeOrig = new WinRect(160, -1000, 2240, -110);
                fake.Windows[(nint)0x5001] = MakeWindow(0x5001, 5101, "chrome", "Chrome_WidgetWin_1", "项目文档 - Chrome", chromeOrig);
                fake.Windows[(nint)0x5002] = MakeWindow(0x5002, 5102, "QQ", "Chrome_WidgetWin_1", "QQ 群聊", qqOrig);
                fake.Windows[(nint)0x5003] = MakeWindow(0x5003, 5103, "Code", "Chrome_WidgetWin_1", "DesktopLayoutVault - VS Code", vscodeOrig);

                int captured = controller.PositionGuard.CaptureCurrentBaseline("初始测试基线");
                Require(captured == 3, $"应捕获 3 个窗口，实际 {captured}。");

                // Monitor powers off and upper display drops off.
                fake.SimulateEnvironmentChanged("display-power-off");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "息屏后应进入防污染冻结状态。");

                fake.Monitors = singleMonitor.ToList();
                fake.SimulateEnvironmentChanged("display-change");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "息屏期间 display-change 不应提前解除冻结。");

                // Monitor wakes up and dual topology reconnects, but Windows pushed Chrome & QQ down by +360px.
                setNow(getNow() + TimeSpan.FromSeconds(30));
                fake.Monitors = dualMonitors.ToList();
                fake.Windows[(nint)0x5001] = fake.Windows[(nint)0x5001] with
                {
                    WindowRect = Offset(chromeOrig, 0, 360),
                    NormalRect = Offset(chromeOrig, 0, 360),
                    ExtendedFrameRect = Offset(chromeOrig, 0, 360)
                };
                fake.Windows[(nint)0x5002] = fake.Windows[(nint)0x5002] with
                {
                    WindowRect = Offset(qqOrig, 0, 360),
                    NormalRect = Offset(qqOrig, 0, 360),
                    ExtendedFrameRect = Offset(qqOrig, 0, 360)
                };
                fake.SimulateEnvironmentChanged("display-power-on");
                Require(!controller.PositionGuard.IsDisplayOffOrLocked, "显式唤醒后应解除息屏标志并进入 10s 冷却冻结。");

                // Wake sweep fires after 1.5s.
                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                controller.RunScheduledSweep("显示器唤醒巡检 (1.5s)");

                Require(fake.Windows[(nint)0x5001].WindowRect == chromeOrig, $"Chrome 未归位：{fake.Windows[(nint)0x5001].WindowRect}");
                Require(fake.Windows[(nint)0x5002].WindowRect == qqOrig, $"QQ 未归位：{fake.Windows[(nint)0x5002].WindowRect}");
                Require(fake.Windows[(nint)0x5003].WindowRect == vscodeOrig, "未漂移的 VS Code 不应被改动。");
                Require(fake.RestoreCalls.Count == 2, $"应仅归位 2 个漂移窗口，实际 {fake.RestoreCalls.Count}。");
                Require(fake.RestoreCalls.All(c => !c.Activate && c.PlacementShowCmd == WindowRescueEvaluator.SwShowNoActivate),
                    "后台唤醒归位必须使用 SW_SHOWNOACTIVATE 且禁止抢焦点。");
            });
        });

        // 3. Pre-sleep / suspend / session-lock anti-pollution freeze clears staged moves & enforces 10s post-wake freeze.
        test("pos-anti-pollution-sleep-and-lock-freeze-blocks-capture-and-clears-staged", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1100, 800);
                fake.Windows[(nint)0x5101] = MakeWindow(0x5101, 5201, "chrome", "Chrome_WidgetWin_1", "Browser", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // Window moves just before sleep; staged entry must be discarded on display-power-off.
                var drifted = Offset(orig, 0, 320);
                fake.Windows[(nint)0x5101] = fake.Windows[(nint)0x5101] with { WindowRect = drifted, NormalRect = drifted };
                fake.SimulateMoveSizeEnd((nint)0x5101);
                Require(controller.PositionGuard.StagedCount == 1, "拖动结束后应进入暂存队列。");

                fake.SimulateEnvironmentChanged("display-power-off");
                Require(controller.PositionGuard.StagedCount == 0 && controller.PositionGuard.IsDisplayOffOrLocked,
                    "息屏必须立即清空暂存队列并冻结捕获。");

                // Spurious display-change during sleep must NOT clear freeze.
                fake.SimulateEnvironmentChanged("display-change");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "息屏中的 display-change 不能解除锁定。");

                // Wake starts 10s freeze window.
                var wakeTime = getNow() + TimeSpan.FromSeconds(20);
                setNow(wakeTime);
                fake.SimulateEnvironmentChanged("display-power-on");
                Require(controller.PositionGuard.CaptureFrozenUntil == wakeTime + WindowPositionController.WakeFreezeDuration,
                    "唤醒后应开启 10 秒防污染冻结窗口。");

                // Non-drag LOCATIONCHANGE pushes during 10s wake freeze are strictly ignored (no pollution).
                setNow(wakeTime + TimeSpan.FromSeconds(5));
                fake.SimulateLocationChanged((nint)0x5101);
                Require(controller.PositionGuard.StagedCount == 0, "唤醒 10 秒冻结期内不应暂存非拖拽的位置变更。");

                // Test power-suspend & session-lock also freeze.
                setNow(wakeTime + TimeSpan.FromSeconds(12));
                fake.SimulateEnvironmentChanged("power-suspend");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "power-suspend 应触发冻结。");
                fake.SimulateEnvironmentChanged("power-resume");
                Require(!controller.PositionGuard.IsDisplayOffOrLocked, "power-resume 应解除休眠标志。");

                fake.SimulateEnvironmentChanged("session-lock");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "session-lock 应触发冻结。");
                fake.SimulateEnvironmentChanged("session-change");
                Require(!controller.PositionGuard.IsDisplayOffOrLocked, "session-change 应解除锁屏标志。");

                // After 10s freeze elapses, user move is accepted again.
                setNow(controller.PositionGuard.CaptureFrozenUntil + TimeSpan.FromSeconds(1));
                fake.SimulateMoveSizeEnd((nint)0x5101);
                Require(controller.PositionGuard.StagedCount == 1, "冻结期结束后应恢复正常用户移动暂存。");
            });
        });

        // 4. Explicit MOVESIZEEND user drag commits after 1.5s and is NOT pulled back.
        test("pos-movesizeend-commits-after-1500ms-and-not-pulled-back", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1200, 820);
                var userMoved = new WinRect(320, 210, 1520, 960);
                fake.Windows[(nint)0x5201] = MakeWindow(0x5201, 5301, "Code", "Chrome_WidgetWin_1", "Editor", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x5201] = fake.Windows[(nint)0x5201] with { WindowRect = userMoved, NormalRect = userMoved };
                fake.SimulateMoveSizeEnd((nint)0x5201);

                setNow(getNow() + TimeSpan.FromMilliseconds(1400));
                Require(controller.PositionGuard.ProcessStagedCommits() == 0, "未满 1.5s 不应提前提交基线。");

                setNow(getNow() + TimeSpan.FromMilliseconds(200));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1, "满 1.5s 应提交用户拖动的新基线。");

                var summary = controller.PositionGuard.RestoreDriftedWindows("测试归位", userInitiated: true);
                Require(summary.Drifted == 0 && fake.RestoreCalls.Count == 0, "用户主动拖动提交后的窗口不应被拉回原位。");
                Require(fake.Windows[(nint)0x5201].WindowRect == userMoved, "窗口应保持用户拖动后的位置。");
            });
        });

        // 5. Ordinary LOCATIONCHANGE requires 5s quiet window and aborts if display event arrives at 3s.
        test("pos-locationchange-requires-5s-quiet-and-aborts-on-display-event", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(120, 100, 1120, 800);
                var moved = new WinRect(400, 350, 1400, 1050);
                fake.Windows[(nint)0x5301] = MakeWindow(0x5301, 5401, "notepad", "Notepad", "Notes", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x5301] = fake.Windows[(nint)0x5301] with { WindowRect = moved, NormalRect = moved };
                fake.SimulateLocationChanged((nint)0x5301);

                setNow(getNow() + TimeSpan.FromSeconds(3));
                Require(controller.PositionGuard.ProcessStagedCommits() == 0, "普通 LOCATIONCHANGE 在 3 秒时不应提交。");

                // Display change at 3s discards staged entry so baseline stays at orig.
                fake.SimulateEnvironmentChanged("display-change");
                setNow(getNow() + TimeSpan.FromSeconds(4));
                Require(controller.PositionGuard.ProcessStagedCommits() == 0, "遭遇显示事件后暂存变更应已作废。");

                var evalAfterAbort = controller.PositionGuard.ScanDrift().Single(e => e.Window.Handle == (nint)0x5301);
                Require(evalAfterAbort.Status == WindowDriftStatus.Drifted, "基线应保持原坐标，窗口应被判为漂移。");

                // After wake freeze expires, clean 5s quiet window commits.
                setNow(controller.PositionGuard.CaptureFrozenUntil + TimeSpan.FromSeconds(1));
                fake.SimulateLocationChanged((nint)0x5301);
                setNow(getNow() + TimeSpan.FromSeconds(5));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1, "完整 5 秒静默窗口后应提交。");
                var evalAfterCommit = controller.PositionGuard.ScanDrift().Single(e => e.Window.Handle == (nint)0x5301);
                Require(evalAfterCommit.Status == WindowDriftStatus.Aligned, "提交后应与新位置对齐。");
            });
        });

        // 6. LockBaseline blocks auto-commits while manual capture/update still works.
        test("pos-lock-baseline-blocks-auto-commits-but-allows-manual-capture", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1000, 760);
                var moved = new WinRect(300, 260, 1200, 920);
                fake.Windows[(nint)0x5401] = MakeWindow(0x5401, 5501, "chrome", "Chrome_WidgetWin_1", "Locked", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                var locked = controller.PositionGuard.GuardSettings;
                locked.LockBaseline = true;
                controller.PositionGuard.ApplySettings(locked);

                fake.Windows[(nint)0x5401] = fake.Windows[(nint)0x5401] with { WindowRect = moved, NormalRect = moved };
                fake.SimulateMoveSizeEnd((nint)0x5401);
                fake.SimulateLocationChanged((nint)0x5401);
                setNow(getNow() + TimeSpan.FromSeconds(10));
                Require(controller.PositionGuard.ProcessStagedCommits() == 0 && controller.PositionGuard.StagedCount == 0,
                    "锁定基线后不应自动暂存或覆盖基线。");
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Drifted,
                    "锁定基线时移动后的窗口仍应相对原基线判为漂移。");

                // Explicit manual update still works.
                controller.PositionGuard.UpdateSingleWindowBaseline((nint)0x5401);
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "锁定基线时手动更新单窗基线仍应生效。");
            });
        });

        // 7. Deterministic 3-pass matching + ambiguity protection.
        test("pos-deterministic-three-pass-matching-and-ambiguity-safety", () =>
        {
            var ePass1 = new WindowPositionEntry { LastHandle = 0x101, ProcessId = 1001, ProcessName = "chrome", ClassName = "Chrome_WidgetWin_1", Title = "Old Tab" };
            var ePass2 = new WindowPositionEntry { LastHandle = 0x102, ProcessId = 1002, ProcessName = "notepad", ClassName = "Notepad", Title = "Work.txt" };
            var ePass3 = new WindowPositionEntry { LastHandle = 0x103, ProcessId = 1003, ProcessName = "QQ", ClassName = "TXGuiFoundation", Title = "Old Chat" };
            var eAmbA = new WindowPositionEntry { LastHandle = 0x104, ProcessId = 1004, ProcessName = "wt", ClassName = "CASCADIA_HOSTING_WINDOW_CLASS", Title = "Shell A" };
            var eAmbB = new WindowPositionEntry { LastHandle = 0x105, ProcessId = 1005, ProcessName = "wt", ClassName = "CASCADIA_HOSTING_WINDOW_CLASS", Title = "Shell B" };

            var live = new List<WindowInspectInfo>
            {
                MakeWindow(0x101, 1001, "chrome", "Chrome_WidgetWin_1", "New Tab Title", new WinRect(0, 0, 800, 600)),         // Pass 1 (Handle+PID+Class)
                MakeWindow(0x902, 9002, "notepad", "Notepad", "Work.txt", new WinRect(0, 0, 800, 600)),                        // Pass 2 (unique Proc+Class+Title)
                MakeWindow(0x903, 9003, "QQ", "TXGuiFoundation", "Different Chat", new WinRect(0, 0, 800, 600)),               // Pass 3 (unique Proc+Class)
                MakeWindow(0x904, 9004, "wt", "CASCADIA_HOSTING_WINDOW_CLASS", "Renamed 1", new WinRect(0, 0, 800, 600)),      // Ambiguous!
                MakeWindow(0x905, 9005, "wt", "CASCADIA_HOSTING_WINDOW_CLASS", "Renamed 2", new WinRect(0, 0, 800, 600))       // Ambiguous!
            };

            var matched = WindowPositionEvaluator.MatchWindows(live, [ePass1, ePass2, ePass3, eAmbA, eAmbB]);
            Require(matched.TryGetValue((nint)0x101, out var m1) && ReferenceEquals(m1, ePass1), "Pass 1 句柄+PID+类名匹配失败。");
            Require(matched.TryGetValue((nint)0x902, out var m2) && ReferenceEquals(m2, ePass2), "Pass 2 唯一进程+类名+标题匹配失败。");
            Require(matched.TryGetValue((nint)0x903, out var m3) && ReferenceEquals(m3, ePass3), "Pass 3 唯一进程+类名匹配失败。");
            Require(!matched.ContainsKey((nint)0x904) && !matched.ContainsKey((nint)0x905), "多实例同名类歧义窗口不应错误交叉匹配。");
        });

        // 8. Minimized window updates NormalPosition only (never pops up), and respects RestoreMinimizedNormalRect toggle.
        test("pos-minimized-window-updates-normal-rect-only-without-popup", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var expectedNormal = new WinRect(180, 120, 1280, 860);
                var driftedNormal = new WinRect(180, 480, 1280, 1220);
                fake.Windows[(nint)0x5501] = MakeWindow(0x5501, 5601, "Code", "Chrome_WidgetWin_1", "MinApp", expectedNormal);
                controller.PositionGuard.CaptureCurrentBaseline();

                // Window is now minimized and its NormalRect drifted by +360px.
                fake.Windows[(nint)0x5501] = fake.Windows[(nint)0x5501] with
                {
                    WindowRect = new WinRect(-32000, -32000, -31840, -31972),
                    NormalRect = driftedNormal,
                    ShowCmd = WindowRescueEvaluator.SwShowMinimized,
                    IsIconic = true
                };

                // Toggle OFF -> should NOT touch minimized window.
                var off = controller.PositionGuard.GuardSettings;
                off.RestoreMinimizedNormalRect = false;
                controller.PositionGuard.ApplySettings(off);
                var evalOff = controller.PositionGuard.ScanDrift().Single();
                Require(evalOff.Status == WindowDriftStatus.Aligned, "关闭最小化同步时应跳过最小化窗口。");

                // Toggle ON -> should repair NormalRect while keeping SW_SHOWMINNOACTIVE (7) & IsIconic == true.
                var on = controller.PositionGuard.GuardSettings;
                on.RestoreMinimizedNormalRect = true;
                controller.PositionGuard.ApplySettings(on);
                var summary = controller.PositionGuard.RestoreDriftedWindows("测试最小化同步", userInitiated: true);
                Require(summary.Restored == 1 && fake.RestoreCalls.Count == 1, "应修复 1 个最小化窗口还原位。");
                var call = fake.RestoreCalls[0];
                Require(call.PreserveMinimized && call.PlacementShowCmd == WindowRescueEvaluator.SwShowMinNoActive,
                    "最小化窗口必须以 SW_SHOWMINNOACTIVE(7) 静默更新，禁止弹出或抢焦点。");
                Require(fake.Windows[(nint)0x5501].IsIconic && fake.Windows[(nint)0x5501].NormalRect == expectedNormal,
                    "修复后窗口应保持最小化且 NormalRect 回到目标值。");
            });
        });

        // 9. Maximized baseline: aligned on target monitor, dropped to normal, wrong monitor, and game-mode skip.
        test("pos-maximized-baseline-aligned-vs-dropped-vs-wrong-monitor-vs-gamemode", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var normalOnUpper = new WinRect(200, -960, 1400, -240);
                var maxOnUpper = new WinRect(-8, -1088, 2568, -32);
                fake.Windows[(nint)0x5601] = MakeWindow(0x5601, 5701, "Code", "Chrome_WidgetWin_1", "MaxEditor", maxOnUpper) with
                {
                    NormalRect = normalOnUpper,
                    ShowCmd = WindowRescueEvaluator.SwShowMaximized,
                    IsZoomed = true
                };
                controller.PositionGuard.CaptureCurrentBaseline();

                // Already maximized on upper monitor -> Aligned.
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "已在目标屏幕最大化的窗口应判为已对齐。");

                // Maximized on WRONG monitor (primary) -> Drifted.
                fake.Windows[(nint)0x5601] = fake.Windows[(nint)0x5601] with
                {
                    WindowRect = new WinRect(-8, -8, 2568, 1408),
                    IsZoomed = true
                };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Drifted,
                    "最大化窗口跑到错误屏幕应判为漂移。");

                // During fullscreen game -> SkippedGameMode!
                fake.FullscreenGameForeground = true;
                var gameSummary = controller.PositionGuard.RestoreDriftedWindows("游戏态测试", userInitiated: false);
                Require(gameSummary.SkippedGameMode == 1 && fake.RestoreCalls.Count == 0,
                    "全屏游戏前台时涉及最大化切换必须返回 SkippedGameMode 且禁止移动。");

                // Leave game mode & drop window to normal on primary -> restore back to maximized on upper monitor.
                fake.FullscreenGameForeground = false;
                fake.Windows[(nint)0x5601] = fake.Windows[(nint)0x5601] with
                {
                    WindowRect = new WinRect(100, 100, 1100, 800),
                    ShowCmd = WindowRescueEvaluator.SwShowNormal,
                    IsZoomed = false
                };
                var restored = controller.PositionGuard.RestoreDriftedWindows("恢复最大化", userInitiated: true);
                Require(restored.Restored == 1 && fake.Windows[(nint)0x5601].IsZoomed,
                    "跌落为普通窗的最大化基线应恢复为最大化。");
                Require(fake.RestoreCalls.Last().TargetMaximized && fake.RestoreCalls.Last().TargetScreenRect.Top < 0,
                    "目标应恢复至上方副屏最大化。");
            });
        });

        // 10. Fixed-size window (WS_THICKFRAME == 0) uses SWP_NOSIZE and preserves exact dimensions.
        test("pos-fixed-size-window-uses-swp-nosize-and-preserves-dimensions", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(500, 300, 920, 600); // 420x300
                fake.Windows[(nint)0x5701] = MakeWindow(0x5701, 5801, "calc-tool", "FixedDlg", "工具弹窗", orig, style: FixedDialogStyle);
                controller.PositionGuard.CaptureCurrentBaseline();

                var drifted = new WinRect(700, 650, 1120, 950); // still 420x300, shifted
                fake.Windows[(nint)0x5701] = fake.Windows[(nint)0x5701] with { WindowRect = drifted, NormalRect = drifted };
                var summary = controller.PositionGuard.RestoreDriftedWindows("固定窗归位", userInitiated: true);
                Require(summary.Restored == 1 && fake.RestoreCalls.Count == 1, "固定尺寸窗口应被归位。");
                Require(fake.RestoreCalls[0].FixedSizeNoSizeFlag, "无 WS_THICKFRAME 窗口必须启用 SWP_NOSIZE。");
                Require(fake.Windows[(nint)0x5701].WindowRect == orig, "固定尺寸窗口应恢复位置且保持原尺寸。");
            });
        });

        // 11. Cross-DPI first move offset triggers at most 1 compensation pass (SetWindowPosCount == 2).
        test("pos-cross-dpi-first-move-offset-triggers-single-compensation-pass", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(200, -900, 1400, -200);
                fake.Windows[(nint)0x5801] = MakeWindow(0x5801, 5901, "chrome", "Chrome_WidgetWin_1", "CrossDpi", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x5801] = fake.Windows[(nint)0x5801] with
                {
                    WindowRect = new WinRect(200, 200, 1400, 900),
                    NormalRect = new WinRect(200, 200, 1400, 900)
                };
                fake.FirstMoveOffsetHandles.Add((nint)0x5801);
                var summary = controller.PositionGuard.RestoreDriftedWindows("跨DPI归位", userInitiated: true);
                Require(summary.Restored == 1 && fake.RestoreCalls.Count == 1 && fake.RestoreCalls[0].SetWindowPosCount == 2,
                    "跨 DPI 首移偏移超过 4px 时应执行且仅执行 1 次补偿 SetWindowPos。");
            });
        });

        // 12. Multi-monitor independent taskbar workspace coordinate conversion.
        test("pos-independent-multi-monitor-taskbar-workspace-conversion", () =>
        {
            var asymMonitors = new List<MonitorState>
            {
                new("PRIMARY", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 },
                new("UPPER", 0, -1080, 2560, 1080, false, 96) { WorkX = 80, WorkY = -1040, WorkWidth = 2480, WorkHeight = 1040 }
            };
            WithIsolatedController(asymMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(200, -960, 1400, -200);
                fake.Windows[(nint)0x5901] = MakeWindow(0x5901, 6001, "Code", "Chrome_WidgetWin_1", "UpperTaskbar", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x5901] = fake.Windows[(nint)0x5901] with
                {
                    WindowRect = new WinRect(200, 200, 1400, 960),
                    NormalRect = new WinRect(200, 200, 1400, 960)
                };
                var summary = controller.PositionGuard.RestoreDriftedWindows("多屏任务栏换算", userInitiated: true);
                Require(summary.Restored == 1 && fake.RestoreCalls.Count == 1, "应完成归位。");
                var ws = fake.RestoreCalls[0].PlacementWorkspaceRect;
                // Upper monitor work offset is (+80, +40), so workspace = screen - (80, 40).
                Require(ws.Left == orig.Left - 80 && ws.Top == orig.Top - 40,
                    $"未按副屏自身任务栏偏移换算工作区坐标：got {ws}, expected ({orig.Left - 80},{orig.Top - 40})。");
            });
        });

        // 13. UIPI (60s), Hung (15s) and Normal (2s) cooldowns + manual bypass.
        test("pos-uipi-hung-and-normal-cooldown-enforcement", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig1 = new WinRect(100, 100, 900, 700);
                var orig2 = new WinRect(200, 120, 1000, 720);
                var orig3 = new WinRect(300, 140, 1100, 740);
                fake.Windows[(nint)0x5A01] = MakeWindow(0x5A01, 6101, "admin-app", "AdminCls", "Admin", orig1);
                fake.Windows[(nint)0x5A02] = MakeWindow(0x5A02, 6102, "hung-app", "HungCls", "Hung", orig2);
                fake.Windows[(nint)0x5A03] = MakeWindow(0x5A03, 6103, "normal-app", "NormCls", "Normal", orig3);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.AccessDeniedHandles.Add((nint)0x5A01);
                fake.HungHandles.Add((nint)0x5A02);
                fake.Windows[(nint)0x5A01] = fake.Windows[(nint)0x5A01] with { WindowRect = Offset(orig1, 0, 200) };
                fake.Windows[(nint)0x5A02] = fake.Windows[(nint)0x5A02] with { WindowRect = Offset(orig2, 0, 200) };
                fake.Windows[(nint)0x5A03] = fake.Windows[(nint)0x5A03] with { WindowRect = Offset(orig3, 0, 200) };

                var first = controller.PositionGuard.RestoreDriftedWindows("自动1", userInitiated: false);
                Require(first.AccessDenied == 1 && first.Failed == 1 && first.Restored == 1,
                    $"首次结果异常：denied={first.AccessDenied}, failed={first.Failed}, restored={first.Restored}");

                // Shift normal window again immediately: all 3 should be in cooldown at +1s.
                fake.Windows[(nint)0x5A03] = fake.Windows[(nint)0x5A03] with { WindowRect = Offset(orig3, 0, 200) };
                setNow(getNow() + TimeSpan.FromSeconds(1));
                var second = controller.PositionGuard.RestoreDriftedWindows("自动2", userInitiated: false);
                Require(second.SkippedCooldown == 3, $"+1s 时三者都应在冷却期，实际跳过 {second.SkippedCooldown}。");

                // At +2.5s: normal (2s) expired; hung (15s) & UIPI (60s) still in cooldown.
                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                var third = controller.PositionGuard.RestoreDriftedWindows("自动3", userInitiated: false);
                Require(third.Restored == 1 && third.SkippedCooldown == 2,
                    $"+2.5s 时普通窗应解冻、Hung/UIPI 仍在冷却：restored={third.Restored}, skipped={third.SkippedCooldown}");

                // At +16s: hung (15s) expired; UIPI (60s) still in cooldown.
                setNow(getNow() + TimeSpan.FromSeconds(14));
                var fourth = controller.PositionGuard.RestoreDriftedWindows("自动4", userInitiated: false);
                Require(fourth.Failed == 1 && fourth.SkippedCooldown == 1,
                    $"+16s 时 Hung 应重试、UIPI 仍在 60s 冷却：failed={fourth.Failed}, skipped={fourth.SkippedCooldown}");

                // Manual userInitiated bypasses UIPI cooldown immediately.
                var manual = controller.PositionGuard.RestoreDriftedWindows("手动触发", userInitiated: true);
                Require(manual.AccessDenied == 1 && manual.SkippedCooldown == 0, "手动触发应绕过冷却期。");
            });
        });

        // 14. Fullscreen game silent mode: normal drifted restored with SW_SHOWNOACTIVATE & zero toast notifications.
        test("pos-fullscreen-game-silent-mode-restores-normal-silently-no-toast", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                int toastCount = 0;
                controller.NotificationRequested += (_, _, _) => toastCount++;

                var orig = new WinRect(120, 120, 1120, 840);
                fake.Windows[(nint)0x5B01] = MakeWindow(0x5B01, 6201, "QQ", "Chrome_WidgetWin_1", "QQ", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x5B01] = fake.Windows[(nint)0x5B01] with { WindowRect = Offset(orig, 0, 300) };
                fake.FullscreenGameForeground = true;

                controller.RunScheduledSweep("游戏态唤醒巡检");
                Require(fake.Windows[(nint)0x5B01].WindowRect == orig, "普通漂移窗口应在后台静默归位。");
                Require(fake.RestoreCalls.Single().Activate == false && fake.RestoreCalls.Single().PlacementShowCmd == WindowRescueEvaluator.SwShowNoActivate,
                    "游戏态归位严禁激活窗口。");
                Require(toastCount == 0, "全屏游戏静默保护下不应弹出任何气泡通知。");
            });
        });

        // 15. Coordinated Layer 1 -> Layer 2 sweep order (Weixin -32000 rescued by L1, Chrome drifted restored by L2).
        test("pos-layer1-anomaly-executes-before-layer2-drift-in-coordinated-sweep", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var weixinOrig = new WinRect(140, 100, 1040, 820);
                var chromeOrig = new WinRect(1100, 100, 2380, 960);
                fake.Windows[(nint)0x5C01] = MakeWindow(0x5C01, 6301, "Weixin", "Qt51514QWindowIcon", "微信", weixinOrig);
                fake.Windows[(nint)0x5C02] = MakeWindow(0x5C02, 6302, "chrome", "Chrome_WidgetWin_1", "Chrome", chromeOrig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // Weixin hits -32000 deadlock (Layer 1); Chrome shifts +360px (Layer 2).
                fake.Windows[(nint)0x5C01] = fake.Windows[(nint)0x5C01] with
                {
                    WindowRect = new WinRect(-32000, -32000, -31100, -31280),
                    NormalRect = new WinRect(-32000, -32000, -31100, -31280)
                };
                fake.Windows[(nint)0x5C02] = fake.Windows[(nint)0x5C02] with
                {
                    WindowRect = Offset(chromeOrig, 0, 360),
                    NormalRect = Offset(chromeOrig, 0, 360)
                };

                var evals = controller.PositionGuard.ScanDrift();
                Require(evals.Single(e => e.Window.Handle == (nint)0x5C01).Status == WindowDriftStatus.Layer1Anomaly,
                    "-32000 异常窗应标记为 Layer1Anomaly 交给 Layer 1 优先处理。");
                Require(evals.Single(e => e.Window.Handle == (nint)0x5C02).Status == WindowDriftStatus.Drifted,
                    "漂移的 Chrome 应标记为 Drifted。");

                var (rescue, drift) = controller.RescueAndRestoreAll("协同测试", userInitiated: true);
                Require(rescue.Rescued == 1 && fake.RescueCalls.Any(c => c.Handle == (nint)0x5C01),
                    "Layer 1 应召回微信 -32000 窗口。");
                Require(drift.Restored >= 1 && fake.RestoreCalls.Any(c => c.Handle == (nint)0x5C02),
                    "Layer 2 应归位漂移的 Chrome 窗口。");
                Require(fake.Windows[(nint)0x5C02].WindowRect == chromeOrig, "Chrome 应回到原位。");
            });
        });

        // 16. Named presets CRUD, duplicate/invalid validation, restore, and persistence reload.
        test("pos-named-presets-crud-validation-and-persistence", () =>
        {
            WithIsolatedController(dualMonitors, (store, fake, controller, _, _) =>
            {
                var rectA = new WinRect(80, 80, 1280, 880);
                var rectB = new WinRect(1300, 80, 2480, 880);
                fake.Windows[(nint)0x5D01] = MakeWindow(0x5D01, 6401, "chrome", "Chrome_WidgetWin_1", "Left", rectA);
                fake.Windows[(nint)0x5D02] = MakeWindow(0x5D02, 6402, "Code", "Chrome_WidgetWin_1", "Right", rectB);

                var preset = controller.PositionGuard.SaveCurrentAsPreset(" 双屏开发 ");
                Require(preset.Name == "双屏开发" && preset.Windows.Count == 2, "保存命名预设失败。");

                // Duplicate name rejected (case-insensitive).
                ExpectThrows<InvalidOperationException>(() => controller.PositionGuard.SaveCurrentAsPreset("双屏开发"));
                // Control char / empty rejected.
                ExpectThrows<InvalidDataException>(() => controller.PositionGuard.SaveCurrentAsPreset("   "));
                ExpectThrows<InvalidDataException>(() => controller.PositionGuard.SaveCurrentAsPreset("bad\nname"));

                // Rename persists.
                controller.PositionGuard.RenamePreset(preset.Id, "双屏工作台");
                Require(controller.PositionGuard.Presets.Single().Name == "双屏工作台", "预设重命名失败。");

                // Move windows away and restore preset.
                fake.Windows[(nint)0x5D01] = fake.Windows[(nint)0x5D01] with { WindowRect = Offset(rectA, 0, 250) };
                fake.Windows[(nint)0x5D02] = fake.Windows[(nint)0x5D02] with { WindowRect = Offset(rectB, 0, 250) };
                var restored = controller.PositionGuard.RestorePreset(preset.Id);
                Require(restored.Restored == 2 && fake.Windows[(nint)0x5D01].WindowRect == rectA && fake.Windows[(nint)0x5D02].WindowRect == rectB,
                    "恢复命名预设未正确归位窗口。");

                // Reload in fresh controller from window-positions.json.
                using var reloaded = new WindowRescueController(store, new FakeWindowSystem { Monitors = dualMonitors.ToList() }, enableTimers: false);
                Require(reloaded.PositionGuard.Presets.Count == 1 && reloaded.PositionGuard.Presets[0].Name == "双屏工作台",
                    "重新加载 window-positions.json 后预设丢失。");

                controller.PositionGuard.DeletePreset(preset.Id);
                Require(controller.PositionGuard.Presets.Count == 0, "删除预设失败。");
            });
        });

        // 17. Corrupt window-positions.json auto-backed up without crashing.
        test("pos-corrupt-positions-json-backed-up-without-crash", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DLV-pos-corrupt-" + Guid.NewGuid().ToString("N"));
            string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            try
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempRoot);
                var store = new LayoutStore();
                const string badJson = "{ \"formatVersion\": 1, \"presets\": [BROKEN";
                File.WriteAllText(Path.Combine(store.RootPath, "window-positions.json"), badJson);

                using var controller = new WindowRescueController(store, new FakeWindowSystem { Monitors = dualMonitors.ToList() }, enableTimers: false);
                Require(controller.PositionGuard.Presets.Count == 0 && !controller.PositionGuard.HasBaselineForCurrentTopology,
                    "损坏文件应安全回退为空文档。");

                var backups = Directory.GetFiles(store.RootPath, "window-positions.corrupt-*.json");
                Require(backups.Length == 1 && File.ReadAllText(backups[0]) == badJson,
                    "损坏的 window-positions.json 未被自动备份保留。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        });

        // 18. Single-step UndoLastRestore reverts both drifted restore and preset restore.
        test("pos-single-step-undo-reverts-drift-and-preset-restores", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var baselineRect = new WinRect(100, 100, 1200, 820);
                var preRestoreRect = new WinRect(100, 460, 1200, 1180);
                fake.Windows[(nint)0x5E01] = MakeWindow(0x5E01, 6501, "chrome", "Chrome_WidgetWin_1", "UndoTest", baselineRect);
                controller.PositionGuard.CaptureCurrentBaseline();
                var preset = controller.PositionGuard.SaveCurrentAsPreset("预设A");

                // Drift restore -> Undo.
                fake.Windows[(nint)0x5E01] = fake.Windows[(nint)0x5E01] with { WindowRect = preRestoreRect, NormalRect = preRestoreRect };
                controller.PositionGuard.RestoreDriftedWindows("测试归位", userInitiated: true);
                Require(fake.Windows[(nint)0x5E01].WindowRect == baselineRect && controller.PositionGuard.HasUndoBatch,
                    "归位后应生成可撤回批次。");

                var undo1 = controller.PositionGuard.UndoLastRestore();
                Require(undo1.Restored == 1 && fake.Windows[(nint)0x5E01].WindowRect == preRestoreRect && !controller.PositionGuard.HasUndoBatch,
                    "单步撤回未能还原到归位前坐标或未清空撤回批次。");
                Require(controller.History.Any(h => h.Trigger.StartsWith("撤回", StringComparison.Ordinal)),
                    "撤回记录应写入共享历史。");

                // Preset restore -> Undo.
                controller.PositionGuard.RestorePreset(preset.Id);
                Require(fake.Windows[(nint)0x5E01].WindowRect == baselineRect && controller.PositionGuard.HasUndoBatch,
                    "恢复预设后应生成可撤回批次。");
                var undo2 = controller.PositionGuard.UndoLastRestore();
                Require(undo2.Restored == 1 && fake.Windows[(nint)0x5E01].WindowRect == preRestoreRect,
                    "预设恢复后撤回失败。");
            });
        });

        // 19. PowerDisplayStateTracker.EvaluateTransition matrix.
        test("pos-power-display-state-tracker-evaluate-transition-matrix", () =>
        {
            var tracker = new PowerDisplayStateTracker();
            Guid g = PowerDisplayStateTracker.GuidConsoleDisplayState;
            Require(tracker.EvaluateTransition(g, 1) == DisplayPowerTransition.None, "首次初始同步不应触发转换。");
            Require(tracker.EvaluateTransition(g, 0) == DisplayPowerTransition.TurnedOff, "On(1)->Off(0) 应返回 TurnedOff。");
            Require(tracker.EvaluateTransition(g, 0) == DisplayPowerTransition.None, "重复 Off(0)->Off(0) 不应重复触发。");
            Require(tracker.EvaluateTransition(g, 1) == DisplayPowerTransition.WokeUp, "Off(0)->On(1) 应返回 WokeUp。");
            Require(tracker.EvaluateTransition(g, 2) == DisplayPowerTransition.None, "On(1)->Dimmed(2) 不应触发息屏或唤醒。");
            Require(tracker.EvaluateTransition(g, 1) == DisplayPowerTransition.None, "Dimmed(2)->On(1) 不应触发唤醒。");
            Require(tracker.EvaluateTransition(Guid.NewGuid(), 0) == DisplayPowerTransition.None, "无关 GUID 不应触发。");
        });

        // 20. StoreSettings.WindowPositionGuard backward compatibility & isolated degradation.
        test("pos-store-settings-backward-compat-and-isolated-degradation", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DLV-pos-settings-" + Guid.NewGuid().ToString("N"));
            string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            try
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempRoot);
                var store = new LayoutStore();
                string settingsPath = Path.Combine(store.RootPath, "settings.json");

                string prefKey = LayoutStore.TopologyKey(dualMonitors);
                string prefLayoutId = Guid.NewGuid().ToString("N");

                // v1.4.0 JSON without windowPositionGuard.
                File.WriteAllText(settingsPath, $$"""
                    {
                      "autoBackup": true,
                      "autoRestore": true,
                      "preferredLayouts": { "{{prefKey}}": "{{prefLayoutId}}" },
                      "windowRescue": { "enabled": true, "hotkey": "Ctrl+Alt+Shift+R" }
                    }
                    """);
                var loadedLegacy = store.LoadSettings();
                Require(loadedLegacy.AutoRestore && loadedLegacy.PreferredLayouts[prefKey] == prefLayoutId
                    && loadedLegacy.WindowPositionGuard.Enabled
                    && loadedLegacy.WindowPositionGuard.DriftThresholdPx == WindowPositionGuardSettings.DefaultDriftThresholdPx,
                    "旧版 v1.4.0 settings.json 升级读取 WindowPositionGuard 默认值失败。");

                // Out-of-range driftThresholdPx degrades ONLY WindowPositionGuard, preserving PreferredLayouts & WindowRescue.
                File.WriteAllText(settingsPath, $$"""
                    {
                      "autoBackup": true,
                      "autoRestore": true,
                      "preferredLayouts": { "{{prefKey}}": "{{prefLayoutId}}" },
                      "windowRescue": { "enabled": true, "hotkey": "Ctrl+Alt+F9" },
                      "windowPositionGuard": { "enabled": false, "driftThresholdPx": 999 }
                    }
                    """);
                int prevWarnings = store.Warnings.Count;
                var degraded = store.LoadSettings();
                Require(degraded.PreferredLayouts[prefKey] == prefLayoutId && degraded.WindowRescue.Hotkey == "Ctrl+Alt+F9",
                    "WindowPositionGuard 损坏时不应影响 PreferredLayouts 或 WindowRescue。");
                Require(degraded.WindowPositionGuard.DriftThresholdPx == WindowPositionGuardSettings.DefaultDriftThresholdPx
                    && store.Warnings.Count > prevWarnings,
                    "越界 driftThresholdPx 应独立降级并记录警告。");

                // Valid round-trip persistence.
                degraded.WindowPositionGuard = new WindowPositionGuardSettings
                {
                    Enabled = true,
                    AutoRestoreOnWakeOrDisplayChange = false,
                    AutoTrackUserMoves = true,
                    LockBaseline = true,
                    RestoreSizeAndMaximized = false,
                    RestoreMinimizedNormalRect = false,
                    DriftThresholdPx = 24
                };
                store.SaveSettings(degraded);
                var roundTrip = store.LoadSettings().WindowPositionGuard;
                Require(roundTrip.Enabled && !roundTrip.AutoRestoreOnWakeOrDisplayChange && roundTrip.LockBaseline
                    && !roundTrip.RestoreSizeAndMaximized && !roundTrip.RestoreMinimizedNormalRect && roundTrip.DriftThresholdPx == 24,
                    "WindowPositionGuard 持久化往返不一致。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        });

        // 21. Excluded windows (ignored process/class, Cloaked, ToolWindow, NoActivate, Owned, Fullscreen) never tracked or moved.
        test("pos-excluded-windows-never-tracked-or-moved", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var r = new WinRect(200, 200, 900, 700);
                fake.Windows[(nint)0x6001] = MakeWindow(0x6001, 7001, "SAO Utils 2", "Qt5QWindow", "Dock", r);
                fake.Windows[(nint)0x6002] = MakeWindow(0x6002, 7002, "explorer", "Progman", "Desktop", r);
                fake.Windows[(nint)0x6003] = MakeWindow(0x6003, 7003, "uwp", "ApplicationFrameWindow", "Cloaked", r) with { IsCloaked = true };
                fake.Windows[(nint)0x6004] = MakeWindow(0x6004, 7004, "tool", "ToolCls", "Float", r, exStyle: (nint)WindowRescueEvaluator.WsExToolWindow);
                fake.Windows[(nint)0x6005] = MakeWindow(0x6005, 7005, "osd", "OsdCls", "OSD", r, exStyle: (nint)WindowRescueEvaluator.WsExNoActivate);
                fake.Windows[(nint)0x6006] = MakeWindow(0x6006, 7006, "app", "DlgCls", "Owned", r) with { HasOwner = true };
                fake.Windows[(nint)0x6007] = MakeWindow(0x6007, 7007, "game", "GameCls", "Fullscreen", new WinRect(0, 0, 2560, 1440));

                int count = controller.PositionGuard.CaptureCurrentBaseline();
                Require(count == 0, $"排除类窗口不应被捕获，实际 {count}。");
                var evals = controller.PositionGuard.ScanDrift();
                Require(evals.All(e => e.Status == WindowDriftStatus.Excluded), "全部排除类窗口应标记为 Excluded。");
            });
        });

        // 22. DriftThresholdPx boundary (7px < 8px Aligned vs 8px >= 8px Drifted) and RestoreSizeAndMaximized toggle.
        test("pos-drift-threshold-boundary-and-size-toggle", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(200, 200, 1200, 800); // 1000x600
                fake.Windows[(nint)0x6101] = MakeWindow(0x6101, 7101, "Code", "Chrome_WidgetWin_1", "Threshold", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // 7px offset < 8px threshold -> Aligned.
                fake.Windows[(nint)0x6101] = fake.Windows[(nint)0x6101] with { WindowRect = Offset(orig, 7, 7) };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "7px 偏移低于 8px 阈值应判为已对齐。");

                // 8px offset >= 8px threshold -> Drifted.
                fake.Windows[(nint)0x6101] = fake.Windows[(nint)0x6101] with { WindowRect = Offset(orig, 8, 0) };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Drifted,
                    "8px 偏移达到 8px 阈值应判为漂移。");

                // RestoreSizeAndMaximized = false: size-only change stays Aligned, maximized stays Aligned, position-only restores pos keeping current size.
                var noSize = controller.PositionGuard.GuardSettings;
                noSize.RestoreSizeAndMaximized = false;
                controller.PositionGuard.ApplySettings(noSize);

                var resizedOnly = new WinRect(200, 200, 1500, 950); // 1300x750 same top-left
                fake.Windows[(nint)0x6101] = fake.Windows[(nint)0x6101] with { WindowRect = resizedOnly, NormalRect = resizedOnly };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "关闭尺寸同步时仅宽高变化不应判为漂移。");

                fake.Windows[(nint)0x6101] = fake.Windows[(nint)0x6101] with { WindowRect = new WinRect(-8, -8, 2568, 1408), IsZoomed = true };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "关闭尺寸与最大化同步时已最大化窗口不应被强行取消最大化。");

                var shiftedResized = new WinRect(350, 400, 1650, 1150); // 1300x750 shifted
                fake.Windows[(nint)0x6101] = fake.Windows[(nint)0x6101] with { WindowRect = shiftedResized, NormalRect = shiftedResized, IsZoomed = false };
                controller.PositionGuard.RestoreDriftedWindows("仅恢复位置", userInitiated: true);
                var finalRect = fake.Windows[(nint)0x6101].WindowRect;
                Require(finalRect.Left == 200 && finalRect.Top == 200 && finalRect.Width == 1300 && finalRect.Height == 750,
                    $"关闭尺寸同步时应仅恢复坐标并保留当前尺寸：{finalRect}");
            });
        });

        // 23. Topology baseline LRU eviction caps at MaxTopologies (16).
        test("pos-topology-baseline-lru-eviction-at-max-16", () =>
        {
            WithIsolatedController(dualMonitors, (store, fake, controller, getNow, setNow) =>
            {
                for (int i = 0; i < 18; i++)
                {
                    setNow(getNow() + TimeSpan.FromMinutes(1));
                    fake.Monitors = [new MonitorState("DISPLAY1", 0, 0, 1600 + i * 20, 1000, true, 96)];
                    fake.Windows.Clear();
                    fake.Windows[(nint)(0x6200 + i)] = MakeWindow(0x6200 + i, 7200 + i, "notepad", "Notepad", "Doc", new WinRect(100, 100, 900, 700));
                    controller.PositionGuard.CaptureCurrentBaseline($"topo-{i}");
                }

                string path = Path.Combine(store.RootPath, "window-positions.json");
                var doc = JsonSerializer.Deserialize<WindowPositionsDocument>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
                Require(doc.TopologyBaselines.Count == WindowPositionsDocument.MaxTopologies,
                    $"拓扑基线应裁剪至 {WindowPositionsDocument.MaxTopologies} 个，实际 {doc.TopologyBaselines.Count}。");
                string oldestKey = LayoutStore.TopologyKey([new MonitorState("DISPLAY1", 0, 0, 1600, 1000, true, 96)]);
                string newestKey = LayoutStore.TopologyKey([new MonitorState("DISPLAY1", 0, 0, 1600 + 17 * 20, 1000, true, 96)]);
                Require(!doc.TopologyBaselines.ContainsKey(oldestKey) && doc.TopologyBaselines.ContainsKey(newestKey),
                    "LRU 裁剪未淘汰最旧拓扑或误删最新拓扑。");
            });
        });

        // 24. RestoreSingleWindow and UpdateSingleWindowBaseline.
        test("pos-single-window-restore-and-baseline-update", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var orig = new WinRect(150, 150, 1150, 850);
                var moved = new WinRect(450, 420, 1450, 1120);
                fake.Windows[(nint)0x6301] = MakeWindow(0x6301, 7301, "chrome", "Chrome_WidgetWin_1", "Single", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.Windows[(nint)0x6301] = fake.Windows[(nint)0x6301] with { WindowRect = moved, NormalRect = moved };
                var attempt = controller.PositionGuard.RestoreSingleWindow((nint)0x6301, "单项归位", userInitiated: true);
                Require(attempt.Outcome == WindowRescueOutcome.Rescued
                    && fake.Windows[(nint)0x6301].WindowRect == orig
                    && controller.PositionGuard.HasUndoBatch,
                    "单项归位失败或未生成撤回记录。");

                // Move again and update single baseline -> becomes Aligned.
                fake.Windows[(nint)0x6301] = fake.Windows[(nint)0x6301] with { WindowRect = moved, NormalRect = moved };
                controller.PositionGuard.UpdateSingleWindowBaseline((nint)0x6301);
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "更新单窗基线后应立即与新位置对齐。");
            });
        });

        // 25. Cold start auto-baseline via ScanAll + OnWindowActivated (no manual CaptureCurrentBaseline needed).
        test("pos-cold-start-auto-baseline-via-scanall-and-window-activated", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var chromeOrig = new WinRect(120, 100, 1320, 900);
                fake.Windows[(nint)0x7101] = MakeWindow(0x7101, 8101, "chrome", "Chrome_WidgetWin_1", "Initial", chromeOrig);

                // Cold start ScanAll stages untracked windows for 5.0s quiet commit.
                controller.ScanAll(updateCache: true);
                Require(controller.PositionGuard.StagedCount == 1 && controller.PositionGuard.TrackedCount == 0,
                    "冷启动 ScanAll 应将未记忆窗口加入 5s 静默暂存队列。");
                setNow(getNow() + TimeSpan.FromSeconds(5));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1 && controller.PositionGuard.TrackedCount == 1,
                    "5s 静默期后冷启动窗口应自动进入基线。");

                // Brand-new window opened later and activated -> auto-enrolled after 5.0s without dragging.
                var qqOrig = new WinRect(1400, 120, 2360, 920);
                fake.Windows[(nint)0x7102] = MakeWindow(0x7102, 8102, "QQ", "TXGuiFoundation", "NewQQ", qqOrig);
                fake.SimulateWindowActivated((nint)0x7102, "foreground");
                Require(controller.PositionGuard.StagedCount == 1, "新激活未记忆窗口应进入 5s 暂存队列。");
                setNow(getNow() + TimeSpan.FromSeconds(5));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1 && controller.PositionGuard.TrackedCount == 2,
                    "新窗口 5s 后应自动入基线。");

                // Sleep/wake drift -> both auto-restored.
                fake.SimulateEnvironmentChanged("display-power-off");
                setNow(getNow() + TimeSpan.FromSeconds(15));
                fake.Windows[(nint)0x7101] = fake.Windows[(nint)0x7101] with { WindowRect = Offset(chromeOrig, 0, 360) };
                fake.Windows[(nint)0x7102] = fake.Windows[(nint)0x7102] with { WindowRect = Offset(qqOrig, 0, 360) };
                fake.SimulateEnvironmentChanged("display-power-on");
                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                controller.RunScheduledSweep("唤醒巡检 (1.5s)");
                Require(fake.Windows[(nint)0x7101].WindowRect == chromeOrig && fake.Windows[(nint)0x7102].WindowRect == qqOrig,
                    "冷启动自动建基线的窗口唤醒漂移后应自动归位。");
            });
        });

        // 26. Background restore NEVER emits activating showCmds (SW_SHOWNORMAL/SW_SHOWMINIMIZED/SW_SHOWMAXIMIZED) and preserves WPF_RESTORETOMAXIMIZED.
        test("pos-background-restore-never-emits-activating-showcmd-and-preserves-restore-to-max", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var normOrig = new WinRect(100, 100, 1100, 800);
                var minNormalOrig = new WinRect(200, 140, 1200, 840);
                var maxOnUpper = new WinRect(-8, -1088, 2568, -32);
                var maxNormUpper = new WinRect(180, -960, 1380, -200);

                fake.Windows[(nint)0x7201] = MakeWindow(0x7201, 8201, "chrome", "Chrome_WidgetWin_1", "Norm", normOrig);
                fake.Windows[(nint)0x7202] = MakeWindow(0x7202, 8202, "Code", "Chrome_WidgetWin_1", "MinFromMax", new WinRect(-32000, -32000, -31840, -31972)) with
                {
                    NormalRect = minNormalOrig,
                    ShowCmd = WindowRescueEvaluator.SwShowMinimized,
                    IsIconic = true,
                    RestoreToMaximized = true
                };
                fake.Windows[(nint)0x7203] = MakeWindow(0x7203, 8203, "wt", "CASCADIA_HOSTING_WINDOW_CLASS", "MaxWin", maxOnUpper) with
                {
                    NormalRect = maxNormUpper,
                    ShowCmd = WindowRescueEvaluator.SwShowMaximized,
                    IsZoomed = true
                };
                controller.PositionGuard.CaptureCurrentBaseline();

                // Drift all three; another app holds foreground focus.
                fake.AnotherAppHasFocus = true;
                fake.Windows[(nint)0x7201] = fake.Windows[(nint)0x7201] with { WindowRect = Offset(normOrig, 0, 300) };
                fake.Windows[(nint)0x7202] = fake.Windows[(nint)0x7202] with { NormalRect = Offset(minNormalOrig, 0, 300) };
                fake.Windows[(nint)0x7203] = fake.Windows[(nint)0x7203] with { WindowRect = new WinRect(100, 100, 1000, 700), IsZoomed = false, ShowCmd = WindowRescueEvaluator.SwShowNormal };

                controller.RunScheduledSweep("后台唤醒巡检");
                Require(fake.RestoreCalls.Count == 3, $"应恢复 3 个窗口，实际 {fake.RestoreCalls.Count}。");
                foreach (var call in fake.RestoreCalls)
                {
                    Require(!call.Activate, "后台巡检归位严禁传 activate=true。");
                    Require(call.PlacementShowCmd is WindowRescueEvaluator.SwShowNoActivate or WindowRescueEvaluator.SwShowMinNoActive,
                        $"后台路径绝不能产生激活类 showCmd，实际收到 {call.PlacementShowCmd}。");
                }
                Require(fake.Windows[(nint)0x7202].IsIconic && fake.Windows[(nint)0x7202].RestoreToMaximized,
                    "最小化自最大化窗口修复后必须保留 WPF_RESTORETOMAXIMIZED。");

                // Even with RestoreSizeAndMaximized = false, fixing minimized NormalRect must NOT wipe RestoreToMaximized!
                var noSize = controller.PositionGuard.GuardSettings;
                noSize.RestoreSizeAndMaximized = false;
                controller.PositionGuard.ApplySettings(noSize);
                fake.Windows[(nint)0x7202] = fake.Windows[(nint)0x7202] with { NormalRect = Offset(minNormalOrig, 0, 260), RestoreToMaximized = true };
                controller.PositionGuard.RestoreDriftedWindows("关闭尺寸同步修复最小化", userInitiated: true);
                Require(fake.Windows[(nint)0x7202].RestoreToMaximized,
                    "RestoreSizeAndMaximized=false 修复最小化 NormalRect 时不得清零原 WPF_RESTORETOMAXIMIZED。");
            });
        });

        // 27. Cross-monitor Aero Snap maximized baseline + frameless maximized tracking + cross-monitor maximize verification.
        test("pos-aero-snap-maximized-secondary-monitor-and-cross-monitor-restore", () =>
        {
            var monitorsWithBorderlessUpper = new List<MonitorState>
            {
                new("PRIMARY", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 },
                new("UPPER", 0, -1080, 2560, 1080, false, 96) { WorkX = 0, WorkY = -1080, WorkWidth = 2560, WorkHeight = 1080 }
            };
            WithIsolatedController(monitorsWithBorderlessUpper, (_, fake, controller, _, _) =>
            {
                // Aero Snap: dragged from Primary (200,100) and snapped maximized onto Upper (0,-1080,2560,0) (frameless exact bounds!).
                fake.Windows[(nint)0x7301] = MakeWindow(0x7301, 8301, "Code", "Chrome_WidgetWin_1", "AeroSnapped", new WinRect(0, -1080, 2560, 0)) with
                {
                    NormalRect = new WinRect(200, 100, 1200, 800), // Win32 rcNormalPosition still on Primary!
                    ShowCmd = WindowRescueEvaluator.SwShowMaximized,
                    IsZoomed = true
                };

                int count = controller.PositionGuard.CaptureCurrentBaseline();
                Require(count == 1, "无任务栏副屏上的无边框最大化窗口不应被误判为全屏游戏排除。");
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "刚记录的副屏 Aero Snap 最大化窗口应立即判为 Aligned，不得误绑到 NormalRect 所在主屏。");

                // Window ends up maximized on WRONG monitor (Primary) after wake -> manual restore unmaximizes first and moves to Upper.
                fake.Windows[(nint)0x7301] = fake.Windows[(nint)0x7301] with
                {
                    WindowRect = new WinRect(-8, -8, 2568, 1408),
                    IsZoomed = true
                };
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Drifted, "错屏最大化应判为漂移。");

                // Verify monitor mismatch readback fails cleanly when blocked.
                fake.CrossMonitorMaxBlockedHandles.Add((nint)0x7301);
                var blocked = controller.PositionGuard.RestoreDriftedWindows("跨屏受阻测试", userInitiated: true);
                Require(blocked.Failed == 1 && blocked.Restored == 0, "跨屏最大化回读未落入目标屏时应返回 VerificationFailed。");

                fake.CrossMonitorMaxBlockedHandles.Remove((nint)0x7301);
                var ok = controller.PositionGuard.RestoreDriftedWindows("跨屏最大化恢复", userInitiated: true);
                Require(ok.Restored == 1 && fake.RestoreCalls.Last().UnmaximizedBeforeCrossMonitorMove
                    && fake.Windows[(nint)0x7301].WindowRect.Top < 0 && fake.Windows[(nint)0x7301].IsZoomed,
                    "已最大化在错屏的窗口必须先还原再跨屏移至目标屏最大化。");
            });
        });

        // 28. Short 2s cooldown allows 4.0s stage re-drift recovery, caps at 2 per round, and resets on delayed DP display-change.
        test("pos-short-cooldown-allows-stage2-re-drift-and-caps-at-two-per-round", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(140, 120, 1340, 900);
                fake.Windows[(nint)0x7401] = MakeWindow(0x7401, 8401, "chrome", "Chrome_WidgetWin_1", "ReDrift", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                fake.SimulateEnvironmentChanged("display-power-on");
                fake.Windows[(nint)0x7401] = fake.Windows[(nint)0x7401] with { WindowRect = Offset(orig, 0, 360) };
                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                controller.RunScheduledSweep("唤醒 (1.5s)");
                Require(fake.Windows[(nint)0x7401].WindowRect == orig, "1.5s 阶段应首次归位。");

                // Explorer/DWM pushes it off again at 2.5s; 4.0s stage (2.5s after 1.5s > 2.0s cooldown) MUST repair it!
                fake.Windows[(nint)0x7401] = fake.Windows[(nint)0x7401] with { WindowRect = Offset(orig, 0, 360) };
                setNow(getNow() + TimeSpan.FromMilliseconds(2500));
                controller.RunScheduledSweep("唤醒 (4.0s)");
                Require(fake.Windows[(nint)0x7401].WindowRect == orig && fake.RestoreCalls.Count == 2,
                    "4.0s 二阶段巡检不应被冷却锁死，应二次归位成功。");

                // Stubborn 3rd push at 5.5s -> 7.5s hits MaxAutoRestoresPerRound (2) and skips to prevent infinite loop.
                fake.Windows[(nint)0x7401] = fake.Windows[(nint)0x7401] with { WindowRect = Offset(orig, 0, 360) };
                setNow(getNow() + TimeSpan.FromMilliseconds(3500));
                controller.RunScheduledSweep("唤醒 (7.5s)");
                Require(fake.RestoreCalls.Count == 2, "同轮唤醒达到单窗上限 2 次后应跳过防死循环。");

                // Delayed DP secondary reconnect triggers display-change -> clears normal cooldown & round cap.
                fake.SimulateEnvironmentChanged("display-change");
                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                controller.RunScheduledSweep("屏幕切换 (1.5s)");
                Require(fake.RestoreCalls.Count == 3 && fake.Windows[(nint)0x7401].WindowRect == orig,
                    "新显示拓扑事件后应重置普通冷却与计数，确保延迟副屏恢复生效。");
            });
        });

        // 29. Explicit MOVESIZEEND during 10s wake freeze pins window against 4.0s/7.5s sweeps & commits after freeze expires.
        test("pos-freeze-period-movesizeend-pins-window-against-stage2-and-commits-post-freeze", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1100, 800);
                var userDrag = new WinRect(420, 260, 1420, 960);
                fake.Windows[(nint)0x7501] = MakeWindow(0x7501, 8501, "chrome", "Chrome_WidgetWin_1", "PinnedDrag", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                var wakeStart = getNow();
                fake.SimulateEnvironmentChanged("display-power-on");

                // At +2.0s during 10s freeze, user explicitly drags Chrome.
                setNow(wakeStart + TimeSpan.FromSeconds(2));
                fake.Windows[(nint)0x7501] = fake.Windows[(nint)0x7501] with { WindowRect = userDrag, NormalRect = userDrag };
                fake.SimulateMoveSizeEnd((nint)0x7501);

                // Stage 2 (4.0s) and Stage 3 (7.5s) MUST skip this user-pinned window!
                setNow(wakeStart + TimeSpan.FromSeconds(4));
                controller.RunScheduledSweep("唤醒 (4.0s)");
                setNow(wakeStart + TimeSpan.FromMilliseconds(7500));
                controller.RunScheduledSweep("唤醒 (7.5s)");
                Require(fake.RestoreCalls.Count == 0 && fake.Windows[(nint)0x7501].WindowRect == userDrag,
                    "冻结期内用户主动 MOVESIZEEND 拖动的窗口绝不能被 4.0s/7.5s 巡检拉回。");

                // After 10s freeze expires (+11.0s), staged drag commits to baseline cleanly.
                setNow(wakeStart + TimeSpan.FromSeconds(11));
                Require(controller.PositionGuard.ProcessStagedCommits() == 1, "冻结结束后用户拖动应自动提交为新基线。");
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "提交后应与用户新位置对齐。");
            });
        });

        // 30. Session lock flushes valid staged moves before freezing; display-power-off still discards them.
        test("pos-session-lock-flushes-valid-staged-moves-and-remote-disconnect-freezes", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1100, 800);
                var snapped = new WinRect(1280, 0, 2560, 1400);
                fake.Windows[(nint)0x7601] = MakeWindow(0x7601, 8601, "Code", "Chrome_WidgetWin_1", "SnappedBeforeLock", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // User presses Win+Right (LOCATIONCHANGE 5s delay), then locks workstation at +2s.
                fake.Windows[(nint)0x7601] = fake.Windows[(nint)0x7601] with { WindowRect = snapped, NormalRect = snapped };
                fake.SimulateLocationChanged((nint)0x7601);
                setNow(getNow() + TimeSpan.FromSeconds(2));
                fake.SimulateEnvironmentChanged("session-lock");
                Require(controller.PositionGuard.IsDisplayOffOrLocked, "锁屏/远程断开应进入冻结态。");

                // Unlock later -> snapped position was flushed before lock, so it stays Aligned!
                setNow(getNow() + TimeSpan.FromSeconds(30));
                fake.SimulateEnvironmentChanged("session-change");
                Require(controller.PositionGuard.ScanDrift().Single().Status == WindowDriftStatus.Aligned,
                    "锁屏前有效的暂存吸附应在锁屏瞬间落盘，解锁后不被拉回。");
            });
        });

        // 31. Undo verifies PID+ClassName, stops pending timers, blocks Stage 2 pullback, and isolates manual vs auto batches.
        test("pos-undo-verifies-pid-class-stops-timers-and-isolates-manual-from-auto-batches", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DLV-pos-undo-iso-" + Guid.NewGuid().ToString("N"));
            string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            try
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempRoot);
                var store = new LayoutStore();
                var fake = new FakeWindowSystem { Monitors = dualMonitors.ToList() };
                DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(8));
                using var controller = new WindowRescueController(store, fake, () => now, enableTimers: true);
                controller.ApplySettings(new WindowRescueSettings(), applyHooksAndHotkey: true, new WindowPositionGuardSettings());

                var orig1 = new WinRect(100, 100, 1000, 760);
                var orig2 = new WinRect(1100, 100, 2100, 760);
                fake.Windows[(nint)0x7701] = MakeWindow(0x7701, 8701, "chrome", "Chrome_WidgetWin_1", "Win1", orig1);
                fake.Windows[(nint)0x7702] = MakeWindow(0x7702, 8702, "QQ", "TXGuiFoundation", "Win2", orig2);
                controller.PositionGuard.CaptureCurrentBaseline();
                var preset = controller.PositionGuard.SaveCurrentAsPreset("手动预设");

                // 1. Manual preset restore creates LastManualUndoBatch.
                var preManual = Offset(orig1, 0, 240);
                fake.Windows[(nint)0x7701] = fake.Windows[(nint)0x7701] with { WindowRect = preManual };
                controller.PositionGuard.RestorePreset(preset.Id, userInitiated: true);
                Require(controller.PositionGuard.LastManualUndoBatch is not null, "手动预设恢复应写入手动撤回批。");

                // 2. Wake sweep starts timers and auto-restores Win2 -> sets LastAutoUndoBatch WITHOUT overwriting LastManualUndoBatch!
                var preAuto = Offset(orig2, 0, 280);
                fake.Windows[(nint)0x7702] = fake.Windows[(nint)0x7702] with { WindowRect = preAuto };
                fake.SimulateEnvironmentChanged("display-power-on");
                Require(controller.HasPendingSweepTimers, "唤醒事件应启动阶段巡检定时器。");
                now += TimeSpan.FromMilliseconds(1500);
                controller.RunScheduledSweep("唤醒 (1.5s)");
                Require(controller.PositionGuard.LastManualUndoBatch is not null && controller.PositionGuard.LastAutoUndoBatch is not null,
                    "自动巡检不得覆盖用户最近的手动撤回批。");

                // 3. Undo #1 reverts manual batch and stops pending Stage 2/3 sweep timers!
                var u1 = controller.PositionGuard.UndoLastRestore();
                Require(u1.Restored == 1 && fake.Windows[(nint)0x7701].WindowRect == preManual && !controller.HasPendingSweepTimers,
                    "撤回操作应还原手动批并停止挂起的 4.0s/7.5s 巡检定时器。");

                // 4. Subsequent 4.0s sweep must NOT pull back undone Win1.
                now += TimeSpan.FromMilliseconds(2500);
                controller.RunScheduledSweep("唤醒 (4.0s)");
                Require(fake.Windows[(nint)0x7701].WindowRect == preManual, "撤回后的窗口不应被后续巡检重新拉回。");

                // 5. Simulate HWND reuse with DIFFERENT PID/ClassName on 0x7702 before Undo #2 -> must safely skip!
                fake.Windows[(nint)0x7702] = MakeWindow(0x7702, 99999, "notepad", "Notepad", "ReusedHandle", new WinRect(50, 50, 500, 400));
                int callsBefore = fake.RestoreCalls.Count;
                var u2 = controller.PositionGuard.UndoLastRestore();
                Require(u2.Restored == 0 && fake.RestoreCalls.Count == callsBefore
                    && fake.Windows[(nint)0x7702].WindowRect == new WinRect(50, 50, 500, 400),
                    "HWND 被其他 PID/类名复用时撤回必须拒绝移动该无关窗口。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        });

        // 32. Pass 3 total-count guard prevents multi-instance Chrome swap & keeps single-window ops consistent.
        test("pos-pass3-multi-instance-chrome-no-cross-window-swap-and-single-match-consistency", () =>
        {
            WithIsolatedController(dualMonitors, (_, fake, controller, _, _) =>
            {
                var leftChrome = new WinRect(40, 80, 1240, 900);
                var rightChrome = new WinRect(1280, 80, 2480, 900);
                fake.Windows[(nint)0x7801] = MakeWindow(0x7801, 8801, "chrome", "Chrome_WidgetWin_1", "GitHub", leftChrome);
                fake.Windows[(nint)0x7802] = MakeWindow(0x7802, 8802, "chrome", "Chrome_WidgetWin_1", "YouTube", rightChrome);
                controller.PositionGuard.CaptureCurrentBaseline();

                // Restart Chrome: new handles/PIDs; window A has "YouTube" (hits Pass 2 -> rightChrome), window B has new title "Docs".
                fake.Windows.Clear();
                var docsRect = new WinRect(300, 300, 1100, 800);
                fake.Windows[(nint)0x9801] = MakeWindow(0x9801, 9801, "chrome", "Chrome_WidgetWin_1", "YouTube", Offset(rightChrome, 0, 200));
                fake.Windows[(nint)0x9802] = MakeWindow(0x9802, 9802, "chrome", "Chrome_WidgetWin_1", "Docs", docsRect);

                var evals = controller.PositionGuard.ScanDrift();
                Require(evals.Single(e => e.Window.Handle == (nint)0x9801).Status == WindowDriftStatus.Drifted,
                    "标题唯一匹配的 Chrome 窗口应经 Pass 2 命中。");
                Require(evals.Single(e => e.Window.Handle == (nint)0x9802).Status == WindowDriftStatus.Untracked,
                    "多开 Chrome 剩余 1 对 1 绝不可经 Pass 3 串配至原 GitHub 基线。");

                // Single-window RestoreSingleWindow on 0x9802 must ALSO see Untracked (not match via single-item list!).
                var single = controller.PositionGuard.RestoreSingleWindow((nint)0x9802, "单项测试", userInitiated: true);
                Require(single.Outcome == WindowRescueOutcome.SkippedNormal && fake.Windows[(nint)0x9802].WindowRect == docsRect,
                    "单项归位必须使用全量实时窗口匹配，不得绕过多开歧义保护。");
            });
        });

        // 33. Layer 1 reuses Layer 2 baseline directly in one move and Layer 2 skips double-moving Layer 1 rescued handles.
        test("pos-layer1-reuses-layer2-baseline-and-skips-double-move-in-coordinated-sweep", () =>
        {
            WithIsolatedController(dualMonitors, (store, fake, controller, _, _) =>
            {
                var weixinOrig = new WinRect(140, 100, 1040, 820);
                var chromeOrig = new WinRect(1100, 100, 2380, 960);
                fake.Windows[(nint)0x7901] = MakeWindow(0x7901, 8901, "Weixin", "WeChatMainWndForPC", "微信", weixinOrig);
                fake.Windows[(nint)0x7902] = MakeWindow(0x7902, 8902, "chrome", "Chrome_WidgetWin_1", "Chrome", chromeOrig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // Simulate cold-start controller (empty validRectCache, loaded saved window-positions.json).
                fake.Windows[(nint)0x7901] = fake.Windows[(nint)0x7901] with
                {
                    WindowRect = new WinRect(-32000, -32000, -31100, -31280),
                    NormalRect = new WinRect(-32000, -32000, -31100, -31280)
                };
                fake.Windows[(nint)0x7902] = fake.Windows[(nint)0x7902] with
                {
                    WindowRect = Offset(chromeOrig, 0, 360),
                    NormalRect = Offset(chromeOrig, 0, 360)
                };

                using var cold = new WindowRescueController(store, fake, enableTimers: false);
                cold.ApplySettings(new WindowRescueSettings(), applyHooksAndHotkey: true, new WindowPositionGuardSettings());
                var (rescue, drift) = cold.RescueAndRestoreAll("冷启动协同", userInitiated: true);

                Require(rescue.Rescued == 1 && drift.Restored == 1,
                    $"期望 Layer 1 召回 1 个、Layer 2 归位 1 个（不重复计数），实际 rescue={rescue.Rescued}, drift={drift.Restored}。");
                Require(fake.RescueCalls.Count == 1 && fake.RestoreCalls.Count == 1,
                    $"微信应由 Layer 1 一步直达基线，Layer 2 仅移动 Chrome：rescueCalls={fake.RescueCalls.Count}, restoreCalls={fake.RestoreCalls.Count}");
                Require(fake.Windows[(nint)0x7901].WindowRect == weixinOrig && fake.Windows[(nint)0x7902].WindowRect == chromeOrig,
                    "微信与 Chrome 均应精准回到各自基线坐标。");
            });
        });

        // 34. DPI change isolates TopologyKey, FromMoveSizeEnd non-stickiness, and StuckRestore VerificationFailed.
        test("pos-dpi-change-isolates-topology-key-and-movesizeend-non-sticky-and-stuck-verify-fail", () =>
        {
            var dpi100 = new List<MonitorState> { new("DISPLAY1", 0, 0, 2560, 1440, true, 96) };
            var dpi150 = new List<MonitorState> { new("DISPLAY1", 0, 0, 2560, 1440, true, 144) };
            Require(LayoutStore.TopologyKey(dpi100) != LayoutStore.TopologyKey(dpi150),
                "同分辨率不同 DPI 缩放必须生成独立 TopologyKey。");

            WithIsolatedController(dualMonitors, (_, fake, controller, getNow, setNow) =>
            {
                var orig = new WinRect(100, 100, 1100, 800);
                var dragged = new WinRect(220, 180, 1220, 880);
                var pushed = new WinRect(220, 540, 1220, 1240);
                fake.Windows[(nint)0x7A01] = MakeWindow(0x7A01, 9001, "chrome", "Chrome_WidgetWin_1", "NonSticky", orig);
                controller.PositionGuard.CaptureCurrentBaseline();

                // MOVESIZEEND followed by LOCATIONCHANGE at DIFFERENT rect resets delay back to 5.0s!
                fake.Windows[(nint)0x7A01] = fake.Windows[(nint)0x7A01] with { WindowRect = dragged, NormalRect = dragged };
                fake.SimulateMoveSizeEnd((nint)0x7A01);
                setNow(getNow() + TimeSpan.FromMilliseconds(500));
                fake.Windows[(nint)0x7A01] = fake.Windows[(nint)0x7A01] with { WindowRect = pushed, NormalRect = pushed };
                fake.SimulateLocationChanged((nint)0x7A01);

                setNow(getNow() + TimeSpan.FromMilliseconds(1500));
                Require(controller.PositionGuard.ProcessStagedCommits() == 0,
                    "坐标再次变化且无 MOVESIZEEND 时必须退回 5.0s 静默期，不得沿用 1.5s 短延迟。");

                // StuckRestoreHandles returns VerificationFailed and does NOT record fake undo.
                fake.StuckRestoreHandles.Add((nint)0x7A01);
                var res = controller.PositionGuard.RestoreDriftedWindows("拒移回读测试", userInitiated: true);
                Require(res.Failed == 1 && res.Restored == 0 && !controller.PositionGuard.HasUndoBatch,
                    "窗口拒绝移动时必须返回 VerificationFailed 且不写入虚假撤回批次。");
            });
        });

        // 35. Dispose flushes pending debounced dirty baseline when enableTimers == true.
        test("pos-dispose-flushes-debounced-dirty-baseline-with-timers-enabled", () =>
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "DLV-pos-dispose-flush-" + Guid.NewGuid().ToString("N"));
            string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            try
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempRoot);
                var store = new LayoutStore();
                var fake = new FakeWindowSystem { Monitors = dualMonitors.ToList() };
                DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(8));
                var moved = new WinRect(320, 220, 1420, 920);
                fake.Windows[(nint)0x7B01] = MakeWindow(0x7B01, 9101, "Code", "Chrome_WidgetWin_1", "FlushOnExit", moved);

                using (var controller = new WindowRescueController(store, fake, () => now, enableTimers: true))
                {
                    controller.ApplySettings(new WindowRescueSettings(), applyHooksAndHotkey: true, new WindowPositionGuardSettings());
                    fake.SimulateMoveSizeEnd((nint)0x7B01);
                    now += TimeSpan.FromMilliseconds(1600);
                    // Commits into dirty state scheduled on 2000ms debounce timer (not yet written to disk!).
                    Require(controller.PositionGuard.ProcessStagedCommits() == 1, "应提交并标记 dirty。");
                } // Dispose() runs immediately before 2s debounce timer fires!

                using var reloaded = new WindowRescueController(store, fake, () => now, enableTimers: false);
                reloaded.ApplySettings(new WindowRescueSettings(), applyHooksAndHotkey: false, new WindowPositionGuardSettings());
                reloaded.PositionGuard.ScanDrift();
                Require(reloaded.PositionGuard.TrackedCount == 1
                    && reloaded.PositionGuard.LastEvaluations.Single().Status == WindowDriftStatus.Aligned,
                    "程序退出 Dispose() 必须立即刷盘未满 2s 防抖的 dirty 基线数据。");
            }
            finally
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        });
    }

    private static void WithIsolatedController(
        List<MonitorState> initialMonitors,
        Action<LayoutStore, FakeWindowSystem, WindowRescueController, Func<DateTimeOffset>, Action<DateTimeOffset>> body)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "DLV-pos-test-" + Guid.NewGuid().ToString("N"));
        string? prevHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        try
        {
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempRoot);
            var store = new LayoutStore();
            var fake = new FakeWindowSystem { Monitors = initialMonitors.ToList() };
            DateTimeOffset now = new(2026, 12, 2, 12, 0, 0, TimeSpan.FromHours(8));

            using var controller = new WindowRescueController(store, fake, () => now, enableTimers: false);
            controller.ApplySettings(new WindowRescueSettings(), applyHooksAndHotkey: true, new WindowPositionGuardSettings());
            body(store, fake, controller, () => now, t => now = t);
        }
        finally
        {
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", prevHome);
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private static WindowInspectInfo MakeWindow(
        long handle,
        int pid,
        string processName,
        string className,
        string title,
        WinRect rect,
        nint? style = null,
        nint exStyle = default) =>
        new(
            Handle: (nint)handle,
            ProcessId: pid,
            ProcessName: processName,
            ClassName: className,
            Title: title,
            WindowRect: rect,
            NormalRect: rect,
            ExtendedFrameRect: rect,
            Style: style ?? StandardStyle,
            ExStyle: exStyle,
            ShowCmd: WindowRescueEvaluator.SwShowNormal,
            IsVisible: true,
            IsIconic: false,
            IsZoomed: false,
            IsCloaked: false,
            HasOwner: false,
            IsChild: false,
            IsOwnProcess: false);

    private static WinRect Offset(WinRect r, int dx, int dy) =>
        new(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void ExpectThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new Exception($"预期抛出 {typeof(TException).Name}，但实际未抛出。");
    }
}
