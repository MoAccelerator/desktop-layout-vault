using System.Runtime.InteropServices;
using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>Offline self-tests for v1.4.0 invisible/offscreen/flat-bar window rescue. Never touches live windows or host data.</summary>
internal static class WindowRescueVerification
{
    private const nint ThickFrame = (nint)WindowRescueEvaluator.WsThickFrame;
    private const nint CaptionOnly = (nint)WindowRescueEvaluator.WsCaption;
    private const nint MainWindowStyle = (nint)(WindowRescueEvaluator.WsCaption | WindowRescueEvaluator.WsThickFrame);

    public static void Run(Action<string, Action> test)
    {
        test("rescue-weixin-minus32000-deadlock-detected-and-rescued", () =>
        {
            using var ctx = CreateContext();
            var weixin = MakeWindow(0x101, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -30880, -31240), new WinRect(-32000, -32000, -30880, -31240));
            ctx.Fake.Windows[weixin.Handle] = weixin;

            var evals = ctx.Controller.ScanAll();
            Require(evals.Count == 1 && evals[0].Anomaly == WindowAnomalyKind.DeadlockMinus32000,
                "微信 -32000 坐标死锁未被识别。");

            var attempt = ctx.Controller.RescueSingleWindow(weixin.Handle, "test", userInitiated: true);
            Require(attempt.Outcome == WindowRescueOutcome.Rescued, "微信 -32000 召回失败：" + attempt.Details);
            Require(ctx.Fake.RescueCalls.Count == 1
                && ctx.Fake.RescueCalls[0].Activate
                && ctx.Fake.RescueCalls[0].PlacementShowCmd == WindowRescueEvaluator.SwShowNormal,
                "手动非游戏态召回应使用 SW_SHOWNORMAL(1) 并激活窗口。");
            var after = ctx.Fake.Windows[weixin.Handle];
            Require(after.WindowRect.Left >= 0 && after.WindowRect.Top >= 0 && after.WindowRect.Right <= 2560 && after.WindowRect.Bottom <= 1400,
                "召回后窗口未落在主屏工作区内：" + after.WindowRect.FormatCompact());
            Require(after.WindowRect.Width == 1120 && after.WindowRect.Height == 760,
                "合理原尺寸 1120×760 应原样保留。");
            Require(after.NormalRect == after.WindowRect, "WINDOWPLACEMENT 正常位置未同步更新。");
        });

        test("rescue-background-and-game-mode-use-sw-shownoactivate", () =>
        {
            using var ctx = CreateContext();
            var w1 = MakeWindow(0x1011, "Weixin", "WeChatMainWndForPC", "微信后台",
                new WinRect(-32000, -32000, -30880, -31240), new WinRect(-32000, -32000, -30880, -31240));
            ctx.Fake.Windows[w1.Handle] = w1;

            var bgAttempt = ctx.Controller.RescueSingleWindow(w1.Handle, "wake", userInitiated: false);
            Require(bgAttempt.Outcome == WindowRescueOutcome.Rescued, "后台召回失败。");
            Require(ctx.Fake.RescueCalls.Count == 1
                && !ctx.Fake.RescueCalls[0].Activate
                && ctx.Fake.RescueCalls[0].PlacementShowCmd == WindowRescueEvaluator.SwShowNoActivate,
                "后台自动召回必须使用 SW_SHOWNOACTIVATE(4) 避免抢焦点。");

            // Dual-monitor with fullscreen game on primary + deadlocked window
            ctx.Fake.FullscreenGameForeground = true;
            var w2 = MakeWindow(0x1012, "Weixin", "WeChatMainWndForPC", "游戏态微信",
                new WinRect(-32000, -32000, -30880, -31240), new WinRect(-32000, -32000, -30880, -31240));
            ctx.Fake.Windows[w2.Handle] = w2;
            var notifications = new List<string>();
            ctx.Controller.NotificationRequested += (t, b, _) => notifications.Add(t + ":" + b);

            var summary = ctx.Controller.RescueAllAnomalies("hotkey", userInitiated: true);
            Require(summary.Rescued == 1 && summary.SilentGameMode, "游戏静默模式下应静默完成召回。");
            var call2 = ctx.Fake.RescueCalls[^1];
            Require(!call2.Activate && call2.PlacementShowCmd == WindowRescueEvaluator.SwShowNoActivate,
                "全屏游戏前台时 SetWindowPlacement 必须用 SW_SHOWNOACTIVATE(4) 且 SetWindowPos 必须用 SWP_NOACTIVATE。");
            Require(notifications.Count == 0, "全屏游戏静默保护下绝不能弹气泡通知。");
        });

        test("rescue-hung-window-skipped-without-blocking-ui", () =>
        {
            using var ctx = CreateContext();
            var hung = MakeWindow(0x1013, "Weixin", "WeChatMainWndForPC", "无响应微信",
                new WinRect(-32000, -32000, -30880, -31240), new WinRect(-32000, -32000, -30880, -31240));
            ctx.Fake.Windows[hung.Handle] = hung;
            ctx.Fake.HungHandles.Add(hung.Handle);

            var a1 = ctx.Controller.RescueSingleWindow(hung.Handle, "auto", userInitiated: false);
            Require(a1.Outcome == WindowRescueOutcome.HungWindow && ctx.Fake.RescueCalls.Count == 0,
                "无响应窗口（IsHungAppWindow）应跳过移动以防冻结 UI。");

            ctx.AdvanceClock(TimeSpan.FromSeconds(5));
            var a2 = ctx.Controller.RescueSingleWindow(hung.Handle, "auto", userInitiated: false);
            Require(a2.Outcome == WindowRescueOutcome.SkippedCooldown, "无响应窗口应进入 15 秒冷却。");
        });

        test("rescue-workspace-coords-per-monitor-independent-taskbars", () =>
        {
            // Primary has 64px left + 48px top taskbar; Top secondary has NO left taskbar and a 40px top taskbar
            var topSecondary = new MonitorState("DISPLAY2", 0, -1080, 2560, 1080, false, 96)
            {
                WorkX = 0, WorkY = -1040, WorkWidth = 2560, WorkHeight = 1040
            };
            var primaryLeftTop = new MonitorState("DISPLAY1", 0, 0, 2560, 1440, true, 96)
            {
                WorkX = 64, WorkY = 48, WorkWidth = 2496, WorkHeight = 1392
            };
            var monitors = new List<MonitorState> { topSecondary, primaryLeftTop };

            // Primary screen rect -> deducts primary (64, 48)
            var primScreen = new WinRect(500, 300, 1500, 900);
            var primWs = WindowRescueEvaluator.ToWorkspaceRect(primScreen, monitors);
            Require(primWs == new WinRect(436, 252, 1436, 852), "主屏工作区换算未正确扣除左/顶任务栏偏移。");
            Require(WindowRescueEvaluator.FromWorkspaceRect(primWs, monitors) == primScreen, "主屏反向换算不一致。");

            // Secondary screen rect -> deducts secondary's own (0, 40), NOT primary's (64, 48)!
            var secScreen = new WinRect(200, -900, 1200, -200);
            var secWs = WindowRescueEvaluator.ToWorkspaceRect(secScreen, monitors);
            Require(secWs == new WinRect(200, -940, 1200, -240), "副屏工作区换算错误借用了主屏任务栏偏移：" + secWs.FormatCompact());
            Require(WindowRescueEvaluator.FromWorkspaceRect(secWs, monitors) == secScreen, "副屏反向换算不一致。");

            using var ctx = CreateContext(monitors);
            var deadlocked = MakeWindow(0x102, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[deadlocked.Handle] = deadlocked;

            var attempt = ctx.Controller.RescueSingleWindow(deadlocked.Handle, "test", userInitiated: true);
            Require(attempt.Outcome == WindowRescueOutcome.Rescued, "左/顶任务栏下召回失败。");
            var call = ctx.Fake.RescueCalls.Single();
            Require(call.PlacementWorkspaceRect.Left == call.TargetScreenRect.Left - 64
                && call.PlacementWorkspaceRect.Top == call.TargetScreenRect.Top - 48,
                "SetWindowPlacement 未写入扣除主屏左/顶任务栏偏移后的工作区坐标。");
            Require(call.TargetScreenRect.Left >= 64 && call.TargetScreenRect.Top >= 48,
                "目标屏幕坐标侵犯了左/顶任务栏。");
        });

        test("rescue-offscreen-disconnected-monitor-sliver-and-cross-top-hung-window", () =>
        {
            using var ctx = CreateContext([new("DISPLAY1", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 }]);
            var offscreen = MakeWindow(0x103, "notepad", "Notepad", "失踪记事本",
                new WinRect(3200, 100, 4100, 750), new WinRect(3200, 100, 4100, 750));
            var thinSliver = MakeWindow(0x104, "notepad", "Notepad", "屏边仅露 20px",
                new WinRect(2540, 120, 3340, 720), new WinRect(2540, 120, 3340, 720));
            // Top monitor disconnected: window hangs from -600 down to +120 (bottom visible, title bar unreachable above top!)
            var topHung = MakeWindow(0x1041, "notepad", "Notepad", "上方断屏跨界挂起窗",
                new WinRect(200, -600, 1200, 120), new WinRect(200, -600, 1200, 120));
            var grabbableBottom = MakeWindow(0x105, "notepad", "Notepad", "底边仍露出 40px 标题栏",
                new WinRect(300, 1360, 1100, 1960), new WinRect(300, 1360, 1100, 1960));

            var s = ctx.Controller.Settings;
            Require(WindowRescueEvaluator.EvaluateAnomaly(offscreen, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.OffscreenNoVisibleArea,
                "完全屏外窗口应判定为 OffscreenNoVisibleArea。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(thinSliver, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.OffscreenNoVisibleArea,
                "仅剩 20px 且标题栏不可抓握的窗口应判定为 OffscreenNoVisibleArea。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(topHung, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.OffscreenNoVisibleArea,
                "上方副屏断开后标题栏挂在屏外无法拖回的跨界窗口应被召回。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(grabbableBottom, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "底边仍露出 40px 标题栏可拖回的窗口不应误判。");
        });

        test("rescue-small-visible-dock-and-taskbar-lyric-bar-never-false-positive", () =>
        {
            using var ctx = CreateContext();
            var narrowDock = MakeWindow(0x1051, "mydock", "DockWnd", "36px 侧边条",
                new WinRect(0, 200, 36, 500), new WinRect(0, 200, 36, 500));
            var tinyBall = MakeWindow(0x1052, "ballapp", "BallWnd", "悬浮球",
                new WinRect(2400, 800, 2430, 830), new WinRect(2400, 800, 2430, 830));
            // Taskbar lyric bar sits in (400, 1404, 1100, 1436) — outside WorkArea (0..1400) but inside physical monitor (0..1440)!
            var taskbarLyric = MakeWindow(0x1053, "musicplayer", "LyricBar", "任务栏歌词",
                new WinRect(400, 1404, 1100, 1436), new WinRect(400, 1404, 1100, 1436));

            var s = ctx.Controller.Settings;
            Require(WindowRescueEvaluator.EvaluateAnomaly(narrowDock, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "完全可见的 36×300 窄 Dock 条绝不能误判为屏外。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(tinyBall, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "完全可见的 30×30 小窗绝不能误判并放大。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(taskbarLyric, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "停靠在任务栏区域的歌词条绝不能误判为屏外。");
        });

        test("rescue-top-secondary-monitor-negative-y-never-false-positive", () =>
        {
            using var ctx = CreateContext();
            var topWin = MakeWindow(0x106, "Code", "Chrome_WidgetWin_1", "上方副屏窗口",
                new WinRect(120, -980, 1760, -80), new WinRect(120, -980, 1760, -80));
            ctx.Fake.Windows[topWin.Handle] = topWin;

            var anomaly = WindowRescueEvaluator.EvaluateAnomaly(topWin, ctx.Controller.Settings, ctx.Fake.Monitors, out _);
            Require(anomaly == WindowAnomalyKind.None, "正常位于上方副屏 (0,-1080) 的窗口绝不能误报。");
        });

        test("rescue-maximized-dwm-minus8-overflow-never-false-positive", () =>
        {
            using var ctx = CreateContext();
            var zoomed = MakeWindow(0x107, "explorer", "CabinetWClass", "文件资源管理器",
                new WinRect(-8, -8, 2568, 1408), new WinRect(200, 120, 1400, 920),
                showCmd: WindowRescueEvaluator.SwShowMaximized, isZoomed: true);
            ctx.Fake.Windows[zoomed.Handle] = zoomed;

            var anomaly = WindowRescueEvaluator.EvaluateAnomaly(zoomed, ctx.Controller.Settings, ctx.Fake.Monitors, out _);
            Require(anomaly == WindowAnomalyKind.None, "最大化窗口 -8px DWM 溢出边绝不能误报。");
        });

        test("rescue-chrome-flat-bar-manual-and-cached-auto-vs-pip-protected", () =>
        {
            using var ctx = CreateContext();
            var s = ctx.Controller.Settings;

            // Chrome Picture-in-Picture (WS_EX_TOPMOST) & untitled Chromium helper must NEVER trigger FlatBarCollapsed
            var chromePip = MakeWindow(0x1081, "chrome", "Chrome_WidgetWin_1", "画中画",
                new WinRect(1800, 900, 2200, 1060), new WinRect(1800, 900, 2200, 1060),
                exStyle: (nint)WindowRescueEvaluator.WsExTopmost);
            var untitledChrome = MakeWindow(0x1082, "chrome", "Chrome_WidgetWin_1", "",
                new WinRect(180, 110, 1460, 164), new WinRect(180, 110, 1460, 164));
            Require(WindowRescueEvaluator.EvaluateAnomaly(chromePip, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "Chrome 置顶画中画（WS_EX_TOPMOST）绝不能误判为扁条。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(untitledChrome, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "无标题 Chromium 辅助窗不应判为扁条。");

            // Uncached flat bar: detected in scan & rescuable manually, but NOT auto-stretched on activate without prior height history
            var chrome = MakeWindow(0x108, "chrome.exe", "Chrome_WidgetWin_1", "Google Chrome",
                new WinRect(180, 110, 1460, 164), new WinRect(180, 110, 1460, 164));
            ctx.Fake.Windows[chrome.Handle] = chrome;
            ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            ctx.Fake.SimulateWindowActivated(chrome.Handle, "foreground");
            Require(ctx.Fake.Windows[chrome.Handle].WindowRect.Height == 54,
                "无正常高度缓存历史时，激活事件不应强行拉高可能是用户故意拖矮的浏览器窗。");

            // Manual rescue still recovers height in place
            var attempt = ctx.Controller.RescueSingleWindow(chrome.Handle, "manual", userInitiated: true);
            Require(attempt.Outcome == WindowRescueOutcome.Rescued, "手动恢复 Chrome 扁条失败。");
            Require(attempt.AfterRect.Left == 180 && attempt.AfterRect.Top == 110 && attempt.AfterRect.Width == 1280,
                "浏览器扁条在屏内时应原地保留 X/Y/Width：" + attempt.AfterRect.FormatCompact());
            Require(attempt.AfterRect.Height >= 560 && attempt.AfterRect.Height <= (int)Math.Round(1400 * 0.85),
                "恢复后的浏览器高度应在 [560, 85%] 范围内：" + attempt.AfterRect.Height);

            // Now chrome HAS normal height cached; collapsing again WILL auto-rescue on activate after cooldown!
            ctx.AdvanceClock(TimeSpan.FromSeconds(5));
            ctx.Fake.Windows[chrome.Handle] = chrome;
            ctx.Fake.SimulateWindowActivated(chrome.Handle, "foreground");
            Require(ctx.Fake.Windows[chrome.Handle].WindowRect.Height >= 560,
                "已缓存过正常高度的浏览器再次塌陷为扁条时，激活应自动恢复。");
        });

        test("rescue-normal-small-tool-and-non-browser-not-flat-bar", () =>
        {
            using var ctx = CreateContext();
            var smallMusicBar = MakeWindow(0x109, "foobar2000", "MainWindow", "迷你播放器",
                new WinRect(200, 200, 720, 260), new WinRect(200, 200, 720, 260));
            var nonResizableChrome = MakeWindow(0x10A, "chrome", "Chrome_WidgetWin_1", "无边框扩展条",
                new WinRect(200, 200, 720, 260), new WinRect(200, 200, 720, 260), style: 0);
            var ownedChromePopup = MakeWindow(0x10B, "chrome", "Chrome_WidgetWin_1", "弹窗",
                new WinRect(200, 200, 720, 260), new WinRect(200, 200, 720, 260), hasOwner: true);
            var s = ctx.Controller.Settings;
            s.ExcludeOwnedWindows = false;

            Require(WindowRescueEvaluator.EvaluateAnomaly(smallMusicBar, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "普通非浏览器小工具条绝不能误判为浏览器扁条。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(nonResizableChrome, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "不可调整大小（无 WS_THICKFRAME）的窗口不应判定为扁条。");
            Require(WindowRescueEvaluator.EvaluateAnomaly(ownedChromePopup, s, ctx.Fake.Monitors, out _) == WindowAnomalyKind.None,
                "有 Owner 的弹窗不应判定为扁条。");
        });

        test("rescue-minimized-cloaked-toolwindow-owned-ignored-fullscreen-protected", () =>
        {
            using var ctx = CreateContext();
            var off = new WinRect(-32000, -32000, -31000, -31400);
            var samples = new[]
            {
                MakeWindow(0x201, "Weixin", "WeChatMainWndForPC", "最小化微信", off, off, showCmd: WindowRescueEvaluator.SwShowMinimized, isIconic: true),
                MakeWindow(0x202, "App", "ApplicationFrameWindow", "虚拟桌面隐藏", off, off, isCloaked: true),
                MakeWindow(0x203, "Tool", "PopupClass", "工具浮窗", off, off, exStyle: (nint)WindowRescueEvaluator.WsExToolWindow),
                MakeWindow(0x204, "Tool", "NoActClass", "无激活浮窗", off, off, exStyle: (nint)WindowRescueEvaluator.WsExNoActivate),
                MakeWindow(0x205, "App", "DialogClass", "附属弹窗", off, off, hasOwner: true),
                MakeWindow(0x206, "SAO Utils 2.exe", "SAO_Main", "SAO Utils 2", off, off),
                MakeWindow(0x207, "AnimaEngine", "PetWnd", "桌宠", off, off),
                MakeWindow(0x208, "explorer", "Shell_TrayWnd", "任务栏", off, off),
                MakeWindow(0x209, "League of Legends", "RiotWindowClass", "无边框全屏游戏", new WinRect(0, 0, 2560, 1440), new WinRect(0, 0, 2560, 1440))
            };
            foreach (var w in samples) ctx.Fake.Windows[w.Handle] = w;

            var summary = ctx.Controller.RescueAllAnomalies("test", userInitiated: true);
            Require(summary.Detected == 0 && summary.Rescued == 0 && ctx.Fake.RescueCalls.Count == 0,
                "受保护窗口（最小化/Cloaked/ToolWindow/NoActivate/Owned/忽略名单/全屏游戏）被误判或移动。");
        });

        test("rescue-hard-refuses-moving-normal-window", () =>
        {
            using var ctx = CreateContext();
            var normal = MakeWindow(0x210, "notepad", "Notepad", "正常文档",
                new WinRect(300, 200, 1200, 820), new WinRect(300, 200, 1200, 820));
            ctx.Fake.Windows[normal.Handle] = normal;

            var attempt = ctx.Controller.RescueSingleWindow(normal.Handle, "manual-force", userInitiated: true);
            Require(attempt.Outcome == WindowRescueOutcome.SkippedNormal, "正常窗口未被硬拒绝。");
            Require(ctx.Fake.RescueCalls.Count == 0, "禁止对正常窗口调用底层移动 API。");
        });

        test("rescue-restores-cached-valid-rect-and-rejects-low-coverage-cache", () =>
        {
            using var ctx = CreateContext();
            var goodRect = new WinRect(240, -900, 1340, -140);
            var w = MakeWindow(0x211, "Weixin", "WeChatMainWndForPC", "微信", goodRect, goodRect);
            ctx.Fake.Windows[w.Handle] = w;
            ctx.Controller.ApplySettings(ctx.Controller.Settings, applyHooksAndHotkey: true);

            ctx.Fake.SimulateLocationChanged(w.Handle);
            Require(ctx.Controller.GetCachedValidRect(w.Handle) == goodRect, "正常窗口位置未写入合法坐标缓存。");

            // Dragging mostly offscreen (only 200px of 1100px visible -> ~18% < 80%) must NOT overwrite good cached rect
            ctx.Fake.Windows[w.Handle] = w with
            {
                WindowRect = new WinRect(2360, 200, 3460, 960),
                NormalRect = new WinRect(2360, 200, 3460, 960)
            };
            ctx.Fake.SimulateLocationChanged(w.Handle);
            Require(ctx.Controller.GetCachedValidRect(w.Handle) == goodRect, "屏边低覆盖率位置污染了优质缓存。");

            // Now deadlock to -32000 while top monitor is still connected
            ctx.Fake.Windows[w.Handle] = w with
            {
                WindowRect = new WinRect(-32000, -32000, -30900, -31240),
                NormalRect = new WinRect(-32000, -32000, -30900, -31240)
            };
            var attempt = ctx.Controller.RescueSingleWindow(w.Handle, "test", userInitiated: false);
            Require(attempt.Outcome == WindowRescueOutcome.Rescued && attempt.AfterRect == goodRect,
                "原屏幕仍在连接时应优先恢复到缓存的合法坐标：" + attempt.AfterRect.FormatCompact());
        });

        test("rescue-falls-back-to-primary-center-when-cached-monitor-disconnected", () =>
        {
            using var ctx = CreateContext();
            var topRect = new WinRect(240, -900, 1340, -140);
            var w = MakeWindow(0x212, "Weixin", "WeChatMainWndForPC", "微信", topRect, topRect);
            ctx.Fake.Windows[w.Handle] = w;
            ctx.Controller.ScanAll(updateCache: true);
            Require(ctx.Controller.GetCachedValidRect(w.Handle) == topRect, "未缓存上方副屏合法坐标。");

            // Disconnect top monitor; only primary (0,0,2560,1440 work 0,0,2560,1400) remains
            ctx.Fake.Monitors = [ctx.Fake.Monitors.Single(m => m.Primary)];
            var attempt = ctx.Controller.RescueSingleWindow(w.Handle, "display-change", userInitiated: false);
            Require(attempt.Outcome == WindowRescueOutcome.Rescued, "副屏断开后窗口召回失败。");
            var r = attempt.AfterRect;
            Require(r.Left == (2560 - 1100) / 2 && r.Top == (1400 - 760) / 2 && r.Width == 1100 && r.Height == 760,
                "缓存所在副屏断开后应回退居中主屏工作区：" + r.FormatCompact());
        });

        test("rescue-160x28-deadlock-reuses-normalrect-and-fixed-dialog-preserves-size", () =>
        {
            var monitors = CreateDualMonitors();

            // 1. 160x28 -32000 stub with valid on-screen NormalRect (1120x760)
            var stubOnScreenNormal = MakeWindow(0x2121, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -31840, -31972),
                new WinRect(200, 150, 1320, 910));
            var target1 = WindowRescueEvaluator.ComputeRescueTarget(stubOnScreenNormal, WindowAnomalyKind.DeadlockMinus32000, null, monitors);
            Require(target1 == new WinRect(200, 150, 1320, 910),
                "160×28 死锁无缓存但 NormalRect 在屏内时应直接恢复到 NormalRect：" + target1.FormatCompact());

            // 2. 160x28 -32000 stub with disconnected-monitor NormalRect (1120x760) -> centered on primary with 1120x760!
            var stubOffscreenNormal = MakeWindow(0x2122, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -31840, -31972),
                new WinRect(3200, 150, 4320, 910));
            var target2 = WindowRescueEvaluator.ComputeRescueTarget(stubOffscreenNormal, WindowAnomalyKind.DeadlockMinus32000, null, monitors);
            Require(target2.Width == 1120 && target2.Height == 760 && target2.Left == (2560 - 1120) / 2,
                "160×28 死锁且 NormalRect 位于断开屏幕时应复用其 1120×760 尺寸居中：" + target2.FormatCompact());

            // 3. Fixed-size dialog (no WS_THICKFRAME, 360x240) must NOT be stretched to 680x500
            var fixedDialog = MakeWindow(0x2123, "app", "#32770", "固定对话框",
                new WinRect(-32000, -32000, -31640, -31760),
                new WinRect(-32000, -32000, -31640, -31760),
                style: CaptionOnly);
            var target3 = WindowRescueEvaluator.ComputeRescueTarget(fixedDialog, WindowAnomalyKind.DeadlockMinus32000, null, monitors);
            Require(target3.Width == 360 && target3.Height == 240,
                "不可调整大小的固定对话框应保持原 360×240 尺寸，不得拉伸：" + target3.FormatCompact());
        });

        test("rescue-size-clamping-tiny-and-oversized-windows", () =>
        {
            var monitors = CreateDualMonitors();
            var tiny = MakeWindow(0x213, "app", "AppWnd", "Tiny",
                new WinRect(-32000, -32000, -31900, -31920), new WinRect(-32000, -32000, -31900, -31920));
            var huge = MakeWindow(0x214, "app", "AppWnd", "Huge",
                new WinRect(-32000, -32000, -29000, -30000), new WinRect(-32000, -32000, -29000, -30000));

            var tinyTarget = WindowRescueEvaluator.ComputeRescueTarget(tiny, WindowAnomalyKind.DeadlockMinus32000, null, monitors);
            Require(tinyTarget.Width == 680 && tinyTarget.Height == 500, "过小可调窗口应钳位至 680×500：" + tinyTarget.FormatCompact());

            var hugeTarget = WindowRescueEvaluator.ComputeRescueTarget(huge, WindowAnomalyKind.DeadlockMinus32000, null, monitors);
            Require(hugeTarget.Width == (int)Math.Round(2560 * 0.85) && hugeTarget.Height == (int)Math.Round(1400 * 0.85),
                "超大窗口应钳位至主屏工作区 85%：" + hugeTarget.FormatCompact());
        });

        test("rescue-batch-emits-single-consolidated-notification-and-respects-suppress", () =>
        {
            using var ctx = CreateContext();
            var notifications = new List<string>();
            ctx.Controller.NotificationRequested += (t, b, _) => notifications.Add(t + ":" + b);

            var w1 = MakeWindow(0x2151, "Weixin", "WeChatMainWndForPC", "微信1",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            var w2 = MakeWindow(0x2152, "QQ", "TXGuiFoundation", "QQ",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[w1.Handle] = w1;
            ctx.Fake.Windows[w2.Handle] = w2;

            var s1 = ctx.Controller.RescueAllAnomalies("wake", userInitiated: false);
            Require(s1.Rescued == 2 && notifications.Count == 1,
                $"批量召回 2 个窗口应合并只发 1 次气泡通知，实际 {notifications.Count} 次。");

            // Panel-originated batch with suppressToast: true emits 0 tray balloons
            notifications.Clear();
            ctx.Fake.Windows[w1.Handle] = w1;
            ctx.AdvanceClock(TimeSpan.FromSeconds(5));
            var s2 = ctx.Controller.RescueAllAnomalies("panel", userInitiated: true, suppressToast: true);
            Require(s2.Rescued == 1 && notifications.Count == 0, "面板内手动点击不应额外弹托盘气泡。");
        });

        test("rescue-uipi-access-denied-records-failure-and-enters-cooldown", () =>
        {
            using var ctx = CreateContext();
            var elevated = MakeWindow(0x216, "Taskmgr", "TaskManagerWindow", "任务管理器（管理员）",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[elevated.Handle] = elevated;
            ctx.Fake.AccessDeniedHandles.Add(elevated.Handle);

            var first = ctx.Controller.RescueSingleWindow(elevated.Handle, "auto", userInitiated: false);
            Require(first.Outcome == WindowRescueOutcome.AccessDeniedUipi && first.Win32Error == 5,
                "UIPI 权限拒绝应明确返回 AccessDeniedUipi。");
            Require(ctx.Controller.History.Count == 1 && ctx.Controller.History[0].Outcome == WindowRescueOutcome.AccessDeniedUipi,
                "UIPI 失败应记录到历史日志。");

            ctx.AdvanceClock(TimeSpan.FromSeconds(10));
            var second = ctx.Controller.RescueSingleWindow(elevated.Handle, "auto", userInitiated: false);
            Require(second.Outcome == WindowRescueOutcome.SkippedCooldown, "UIPI 窗口冷却期内应跳过，禁止死循环。");
            Require(ctx.Fake.RescueCalls.Count == 1, "UIPI 冷却期内不应重复调用 RescueWindow。");

            ctx.AdvanceClock(TimeSpan.FromSeconds(51));
            var third = ctx.Controller.RescueSingleWindow(elevated.Handle, "auto", userInitiated: false);
            Require(third.Outcome == WindowRescueOutcome.AccessDeniedUipi && ctx.Fake.RescueCalls.Count == 2,
                "UIPI 冷却期满后应允许重新尝试。");
        });

        test("rescue-cooldown-prevents-rapid-repeat-but-expires-cleanly", () =>
        {
            using var ctx = CreateContext();
            var stuck = MakeWindow(0x217, "app", "AppWnd", "卡死窗口",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[stuck.Handle] = stuck;
            ctx.Fake.StuckHandles.Add(stuck.Handle);

            var a1 = ctx.Controller.RescueSingleWindow(stuck.Handle, "auto", userInitiated: false);
            Require(a1.Outcome == WindowRescueOutcome.VerificationFailed, "回读仍异常时应返回 VerificationFailed。");

            ctx.AdvanceClock(TimeSpan.FromSeconds(1));
            var a2 = ctx.Controller.RescueSingleWindow(stuck.Handle, "auto", userInitiated: false);
            Require(a2.Outcome == WindowRescueOutcome.SkippedCooldown && ctx.Fake.RescueCalls.Count == 1,
                "3 秒普通冷却期内应防抖跳过。");

            ctx.AdvanceClock(TimeSpan.FromSeconds(3));
            var a3 = ctx.Controller.RescueSingleWindow(stuck.Handle, "auto", userInitiated: false);
            Require(a3.Outcome == WindowRescueOutcome.VerificationFailed && ctx.Fake.RescueCalls.Count == 2,
                "3 秒冷却结束后应恢复检测。");
        });

        test("rescue-activate-and-conservative-two-stage-environment-sweep", () =>
        {
            using var ctx = CreateContext();
            ctx.Controller.ApplySettings(ctx.Controller.Settings, applyHooksAndHotkey: true);

            // 1. Activate intercepts -32000 immediately
            var weixin = MakeWindow(0x218, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -30880, -31240), new WinRect(-32000, -32000, -30880, -31240));
            ctx.Fake.Windows[weixin.Handle] = weixin;
            ctx.Fake.SimulateWindowActivated(weixin.Handle, "foreground");
            Require(ctx.Fake.Windows[weixin.Handle].WindowRect.Left >= 0, "激活事件未零延迟拉回 -32000 窗口。");

            // 2. Previously cached window moved offscreen after disconnect IS rescued by background sweep
            var cachedNote = MakeWindow(0x219, "notepad", "Notepad", "已缓存记事本",
                new WinRect(200, 150, 1000, 750), new WinRect(200, 150, 1000, 750));
            ctx.Fake.Windows[cachedNote.Handle] = cachedNote;
            ctx.Controller.ScanAll(updateCache: true);
            ctx.Fake.Windows[cachedNote.Handle] = cachedNote with
            {
                WindowRect = new WinRect(5000, 100, 5800, 700),
                NormalRect = new WinRect(5000, 100, 5800, 700)
            };

            // 3. Never-seen-on-screen offscreen window is skipped by conservative background sweep (only manual/hotkey touches it)
            var neverSeen = MakeWindow(0x2191, "helper", "HiddenOffscreen", "故意停放屏外",
                new WinRect(6000, 100, 6600, 500), new WinRect(6000, 100, 6600, 500));
            ctx.Fake.Windows[neverSeen.Handle] = neverSeen;

            // 4. Uncached -32000 main window (WS_CAPTION | WS_THICKFRAME) IS rescued by background sweep
            var uncachedDeadlock = MakeWindow(0x2192, "QQ", "TXGuiFoundation", "QQ",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[uncachedDeadlock.Handle] = uncachedDeadlock;

            ctx.Controller.RunScheduledSweep("屏幕切换巡检 (1.5s)");
            Require(ctx.Fake.Windows[cachedNote.Handle].WindowRect.Left >= 0 && ctx.Fake.Windows[cachedNote.Handle].WindowRect.Right <= 2560,
                "有屏内缓存记录的屏外窗口应被双阶段巡检召回。");
            Require(ctx.Fake.Windows[uncachedDeadlock.Handle].WindowRect.Left >= 0,
                "无缓存的 -32000 主窗口应被双阶段巡检召回。");
            Require(ctx.Fake.Windows[neverSeen.Handle].WindowRect.Left == 6000,
                "从未进过屏的非死锁屏外窗不应被后台保守巡检擅自移动。");
        });

        test("rescue-power-display-state-tracker-ignores-initial-and-dimmed", () =>
        {
            var tracker = new PowerDisplayStateTracker();
            var consoleGuid = PowerDisplayStateTracker.GuidConsoleDisplayState;
            var monGuid = PowerDisplayStateTracker.GuidMonitorPowerOn;

            // Initial registration broadcasts (state=1) must NEVER fire wake sweep
            Require(!tracker.ShouldTriggerDisplayWake(consoleGuid, 1), "首次注册同步广播不应触发巡检。");
            Require(!tracker.ShouldTriggerDisplayWake(monGuid, 1), "首次注册 MonitorPowerOn 不应触发巡检。");
            // On(1) -> Dimmed(2) -> On(1) must NOT trigger
            Require(!tracker.ShouldTriggerDisplayWake(consoleGuid, 2), "On->Dimmed 变暗不应触发唤醒巡检。");
            Require(!tracker.ShouldTriggerDisplayWake(consoleGuid, 1), "Dimmed->On 不应触发唤醒巡检。");
            // On(1) -> Off(0) -> On(1) MUST trigger exactly once
            Require(!tracker.ShouldTriggerDisplayWake(consoleGuid, 0), "屏幕关闭不应触发唤醒巡检。");
            Require(tracker.ShouldTriggerDisplayWake(consoleGuid, 1), "Off(0)->On(1) 真实点亮必须触发唤醒巡检。");
            Require(!tracker.ShouldTriggerDisplayWake(consoleGuid, 1), "重复 On(1) 广播不应重复触发。");
        });

        test("rescue-hotkey-hardened-policy-and-winforms-key-parsing", () =>
        {
            Require(WindowHotkey.TryParse("", out var empty, out var err) && empty.IsEmpty && err is null,
                "空字符串应合法并代表已移除快捷键。");
            Require(WindowHotkey.TryParse("shift + alt + ctrl + r", out var norm, out err)
                && norm.Normalized == "Ctrl+Alt+Shift+R"
                && (norm.RegistrationModifiers & WindowHotkey.ModNoRepeat) != 0,
                "有效热键应规范化并附加 MOD_NOREPEAT。");
            Require(WindowHotkey.TryParse("Ctrl+F12", out var f12, out _) && f12.Normalized == "Ctrl+F12", "应支持单修饰 + 功能键组合。");
            Require(WindowHotkey.TryParse("Shift+F13", out var f13, out _) && f13.Normalized == "Shift+F13", "F13-F24 允许单独 Shift。");
            Require(WindowHotkey.TryFromWinFormsKey(Keys.R, ctrl: true, alt: true, shift: false, win: false, out var wf, out _)
                && wf.Normalized == "Ctrl+Alt+R", "TryFromWinFormsKey 应规范化有效组合键。");
            Require(!WindowHotkey.TryFromWinFormsKey(Keys.R, ctrl: false, alt: false, shift: true, win: false, out _, out _),
                "TryFromWinFormsKey 必须拒绝 Shift+R 保护全局大写输入。");

            foreach (string bad in new[]
            {
                "R", "F9", "Ctrl", "Ctrl+Alt", "Ctrl++R", "Ctrl+Ctrl+R",
                "Shift+R", "Shift+1", "Shift+F9", "Shift+Delete", "Shift+Insert",
                "Ctrl+S", "Ctrl+A", "Ctrl+F", "Ctrl+W", "Ctrl+C", "Ctrl+V", "Ctrl+X", "Ctrl+Z", "Alt+R", "Win+L",
                "Ctrl+Alt+Delete", "Alt+Tab", "Alt+Shift+Tab", "Alt+F4", "Alt+Space", "Alt+Esc", "Ctrl+Esc", "Ctrl+Shift+Esc", "Ctrl+Insert"
            })
            {
                Require(!WindowHotkey.TryParse(bad, out _, out string? badErr) && !string.IsNullOrWhiteSpace(badErr),
                    $"非法或危险热键“{bad}”未被拒绝。");
            }
        });

        test("rescue-hotkey-runtime-change-suspend-remove-and-conflict", () =>
        {
            using var ctx = CreateContext();
            var s = ctx.Controller.Settings;
            var state1 = ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            Require(state1.Status == HotkeyStatus.Registered && ctx.Fake.RegisteredHotkey.Normalized == "Ctrl+Alt+Shift+R",
                "默认快捷键未成功注册。");

            // Suspend during recording and resume cleanly
            ctx.Controller.SetHotkeySuspended(true);
            Require(ctx.Fake.RegisteredHotkey.IsEmpty, "录制快捷键期间应临时注销当前全局热键。");
            ctx.Controller.SetHotkeySuspended(false);
            Require(ctx.Fake.RegisteredHotkey.Normalized == "Ctrl+Alt+Shift+R", "取消录制后应自动恢复原快捷键。");

            // Conflict detection
            ctx.Fake.ConflictingHotkeys.Add("Ctrl+Alt+W");
            s.Hotkey = "Ctrl+Alt+W";
            var conflict = ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            Require(conflict.Status == HotkeyStatus.Conflict && conflict.Message.Contains("占用"),
                "热键冲突状态未正确报告。");

            // Switch to free hotkey
            s.Hotkey = "Ctrl+Shift+F9";
            var state2 = ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            Require(state2.Status == HotkeyStatus.Registered && ctx.Fake.RegisteredHotkey.Normalized == "Ctrl+Shift+F9",
                "运行时切换热键失败。");

            // Disable guard pauses monitoring & unregisters hotkey
            s.Enabled = false;
            var paused = ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            Require(!ctx.Fake.MonitoringActive && ctx.Fake.RegisteredHotkey.IsEmpty && paused.Status == HotkeyStatus.Disabled,
                "暂停守护后未释放钩子与热键。");

            // Re-enable and then remove hotkey completely
            s.Enabled = true;
            s.Hotkey = "";
            var removed = ctx.Controller.ApplySettings(s, applyHooksAndHotkey: true);
            Require(ctx.Fake.MonitoringActive && removed.Status == HotkeyStatus.Disabled && ctx.Fake.RegisteredHotkey.IsEmpty,
                "清空快捷键后未彻底注销移除。");
        });

        test("rescue-settings-v13-compat-null-and-isolated-degradation", () =>
        {
            using var ctx = CreateContext();
            string settingsPath = Path.Combine(ctx.Store.RootPath, "settings.json");
            string prefKey = new string('a', 64);
            string prefLayoutId = Guid.NewGuid().ToString("N");

            // 1. v1.3.0 JSON without windowRescue field
            LayoutStore.AtomicWriteText(settingsPath, $$"""
            {
              "autoBackup": true,
              "autoRestore": true,
              "preferredLayouts": { "{{prefKey}}": "{{prefLayoutId}}" }
            }
            """);
            StoreSettings loadedV13 = ctx.Store.LoadSettings();
            if (loadedV13.WindowRescue is null)
                throw new Exception("v1.3.0 旧 settings.json 向后兼容反序列化未补全默认异常窗口恢复配置。");
            Require(loadedV13.AutoRestore && loadedV13.PreferredLayouts[prefKey] == prefLayoutId
                && loadedV13.WindowRescue.Enabled
                && loadedV13.WindowRescue.Hotkey == WindowRescueSettings.DefaultHotkey
                && loadedV13.WindowRescue.IgnoredProcesses.Contains("SAO Utils 2"),
                "v1.3.0 旧 settings.json 加载异常。");

            // 2. Explicit "windowRescue": null
            LayoutStore.AtomicWriteText(settingsPath, $$"""
            {
              "autoBackup": true,
              "autoRestore": true,
              "preferredLayouts": { "{{prefKey}}": "{{prefLayoutId}}" },
              "windowRescue": null
            }
            """);
            StoreSettings loadedNull = ctx.Store.LoadSettings();
            Require(loadedNull.WindowRescue is not null && loadedNull.WindowRescue.Hotkey == WindowRescueSettings.DefaultHotkey,
                "windowRescue 为 null 时应回退默认配置。");

            // 3. Invalid windowRescue hotkey must degrade ONLY WindowRescue, preserving PreferredLayouts & AutoRestore!
            LayoutStore.AtomicWriteText(settingsPath, $$"""
            {
              "autoBackup": false,
              "autoRestore": true,
              "preferredLayouts": { "{{prefKey}}": "{{prefLayoutId}}" },
              "windowRescue": { "hotkey": "Shift+R" }
            }
            """);
            StoreSettings degraded = ctx.Store.LoadSettings();
            Require(!degraded.AutoBackup && degraded.AutoRestore && degraded.PreferredLayouts[prefKey] == prefLayoutId,
                "损坏的 windowRescue 不应连带重置用户的 PreferredLayouts 与自动恢复设置。");
            Require(degraded.WindowRescue.Hotkey == WindowRescueSettings.DefaultHotkey,
                "损坏的 windowRescue 应独立回退为默认配置。");

            // 4. Case-insensitive deduplication & empty hotkey round-trip
            degraded.WindowRescue.Hotkey = "";
            degraded.WindowRescue.IgnoredProcesses.Add("MyCustomOverlay");
            degraded.WindowRescue.IgnoredProcesses.Add("mycustomoverlay");
            ctx.Store.SaveSettings(degraded);
            StoreSettings reloaded = ctx.Store.LoadSettings();
            Require(reloaded.WindowRescue.Hotkey == ""
                && reloaded.WindowRescue.IgnoredProcesses.Count(p => p.Equals("MyCustomOverlay", StringComparison.OrdinalIgnoreCase)) == 1,
                "自定义移除快捷键与忽略白名单去重持久化不一致。");

            // 5. SaveSettings rejects dangerous hotkey
            reloaded.WindowRescue.Hotkey = "Ctrl+S";
            bool rejected = false;
            try { ctx.Store.SaveSettings(reloaded); }
            catch (InvalidDataException) { rejected = true; }
            Require(rejected, "ValidateSettings 未拒绝单修饰字母热键 Ctrl+S。");
        });

        test("rescue-history-ring-buffer-persistence-corrupt-backup-and-clear", () =>
        {
            using var ctx = CreateContext();
            var dead = MakeWindow(0x220, "Weixin", "WeChatMainWndForPC", "微信",
                new WinRect(-32000, -32000, -31000, -31300), new WinRect(-32000, -32000, -31000, -31300));
            ctx.Fake.Windows[dead.Handle] = dead;
            ctx.Fake.StuckHandles.Add(dead.Handle);

            for (int i = 0; i < 205; i++)
            {
                ctx.AdvanceClock(TimeSpan.FromSeconds(5));
                ctx.Controller.RescueSingleWindow(dead.Handle, "loop", userInitiated: false);
            }
            Require(ctx.Controller.History.Count == WindowRescueController.MaxHistoryEntries,
                $"召回历史应严格限制为 {WindowRescueController.MaxHistoryEntries} 条，实际 {ctx.Controller.History.Count}。");

            using var reloaded = new WindowRescueController(ctx.Store, new FakeWindowSystem { Monitors = CreateDualMonitors() }, enableTimers: false);
            Require(reloaded.History.Count == WindowRescueController.MaxHistoryEntries, "重启后召回历史未正确从 JSON 恢复。");

            reloaded.ClearHistory();
            Require(reloaded.History.Count == 0, "ClearHistory 未清空内存日志。");
            string histPath = Path.Combine(ctx.Store.RootPath, "window-rescue-history.json");
            Require(File.Exists(histPath) && JsonSerializer.Deserialize<List<WindowRescueRecord>>(File.ReadAllText(histPath))!.Count == 0,
                "ClearHistory 未原子持久化空列表。");

            // Corrupt history file must be backed up as window-rescue-history.corrupt-*.json before any overwrite
            File.WriteAllText(histPath, "{ corrupt-json!!!");
            using var fromCorrupt = new WindowRescueController(ctx.Store, new FakeWindowSystem { Monitors = CreateDualMonitors() }, enableTimers: false);
            var backups = Directory.GetFiles(ctx.Store.RootPath, "window-rescue-history.corrupt-*.json");
            Require(backups.Length == 1 && File.ReadAllText(backups[0]).Contains("corrupt-json", StringComparison.Ordinal),
                "损坏的历史日志文件未按约定备份保留。");
        });

        test("rescue-pinvoke-marshaling-stubs-prelink-valid", () =>
        {
            Marshal.PrelinkAll(typeof(Win32WindowSystem));
            Marshal.PrelinkAll(typeof(NativeDesktop));
        });
    }

    private static List<MonitorState> CreateDualMonitors() =>
    [
        new("DISPLAY2", 0, -1080, 2560, 1080, false, 96) { WorkX = 0, WorkY = -1080, WorkWidth = 2560, WorkHeight = 1080 },
        new("DISPLAY1", 0, 0, 2560, 1440, true, 96) { WorkX = 0, WorkY = 0, WorkWidth = 2560, WorkHeight = 1400 }
    ];

    private static WindowInspectInfo MakeWindow(
        nint handle,
        string processName,
        string className,
        string title,
        WinRect windowRect,
        WinRect normalRect,
        nint style = MainWindowStyle,
        nint exStyle = 0,
        int showCmd = WindowRescueEvaluator.SwShowNormal,
        bool isVisible = true,
        bool isIconic = false,
        bool isZoomed = false,
        bool isCloaked = false,
        bool hasOwner = false,
        bool isChild = false,
        bool isOwnProcess = false) =>
        new(handle, (int)handle + 1000, processName, className, title, windowRect, normalRect, windowRect,
            style, exStyle, showCmd, isVisible, isIconic, isZoomed, isCloaked, hasOwner, isChild, isOwnProcess);

    private static TestContext CreateContext(List<MonitorState>? monitors = null) =>
        new(monitors ?? CreateDualMonitors());

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class TestContext : IDisposable
    {
        private readonly string? previousHome;
        private readonly string tempDir;
        private DateTimeOffset now = new(2026, 12, 1, 9, 30, 0, TimeSpan.FromHours(8));

        public LayoutStore Store { get; }
        public FakeWindowSystem Fake { get; }
        public WindowRescueController Controller { get; }

        public TestContext(List<MonitorState> monitors)
        {
            previousHome = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            tempDir = Path.Combine(Path.GetTempPath(), "DesktopLayoutVault-rescue-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", tempDir);
            Store = new LayoutStore();
            Fake = new FakeWindowSystem { Monitors = monitors };
            Controller = new WindowRescueController(Store, Fake, () => now, enableTimers: false);
        }

        public void AdvanceClock(TimeSpan delta) => now += delta;

        public void Dispose()
        {
            Controller.Dispose();
            Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", previousHome);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }
}
