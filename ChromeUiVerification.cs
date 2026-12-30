using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>Offline only. Temporary HWNDs stay transparent, including during native maximize/restore.</summary>
internal static class ChromeUiVerification
{
    public static void Run(Action<string, Action> test)
    {
        using var noActivation = new TestThreadActivationGuard();
        test("chrome-assembly-prelink-all", () =>
        {
            foreach (Type type in typeof(Program).Assembly.GetTypes()) Marshal.PrelinkAll(type);
        });

        test("chrome-uia-client-caption-and-content", () => VerifyUiaClient(destroy: false));
        test("chrome-uia-destroy-handle-disconnect", () => VerifyUiaClient(destroy: true));

        test("chrome-dpi-performautoscale-150", () => AtScale(1F, () =>
        {
            using var form = new DpiProbeForm { Size = new(600, 400), MinimumSize = new(400, 300) };
            form.PrepareOfflinePreview(form.DeviceDpi == 96 ? 64F : form.DeviceDpi / 1.5F);
            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            form.Controls.Add(grid);
            Require(UiTheme.PreviewScale == 1F && form.AutoScaleMode != AutoScaleMode.Dpi, "控件树构建前已消耗设计 DPI");
            form.Show();
            void VerifyScale()
            {
                Require(form.AutoScaleMode == AutoScaleMode.Dpi && form.AutoScaleDimensions == form.CurrentAutoScaleDimensions,
                    "WinForms 尚未完成自动缩放");
                Require(form.Size == new Size(900, 600) && form.MinimumSize == new Size(600, 450),
                    $"系统缩放未正确应用于窗体 {form.Size} 和最小尺寸 {form.MinimumSize}");
                Require(grid.ColumnStyles[0].Width == 240 && grid.RowStyles[0].Height == 72 &&
                    grid.GetColumnWidths()[0] == 240 && grid.GetRowHeights()[0] == 72, "固定行列未缩放到 150%");
            }
            VerifyScale();
            form.PerformAutoScale();
            form.Recreate();
            VerifyScale();
        }));

        foreach (float factor in new[] { 1.25F, 1.5F, 2F })
        {
            test($"chrome-dpi-main-and-autosize-{factor * 100}", () => AtScale(1F, () =>
            {
                using var form = new MainForm(isRenderPreview: true, startOnRescueTab: true);
                Require(!form.IsHandleCreated, "派生窗体构造期间提前创建了 HWND");
                form.PrepareOfflinePreview(form.DeviceDpi / factor);
                form.Show();
                Size Scaled(int w, int h) => Size.Round(new SizeF(w * factor, h * factor));
                Require(form.Size == Scaled(1240, 840) && form.MinimumSize == Scaled(1080, 740),
                    $"主窗系统缩放错误 {form.Size} / {form.MinimumSize}");
                var panel = Descendants(form).OfType<WindowRescuePanel>().Single();
                var recorder = Descendants(panel).Single(c => c.AccessibleName == "录制全局快捷键");
                Require(recorder.Size == Scaled(236, 34), $"守护面板内控件缩放次数错误 {recorder.Size}");
                using var dialog = VaultDialog.CreatePreview();
                dialog.PrepareOfflinePreview(dialog.DeviceDpi / factor);
                dialog.Show();
                var label = Descendants(dialog).OfType<Label>().Single();
                Require(dialog.AutoSize && dialog.MinimumSize.Width == Scaled(410, 0).Width &&
                    dialog.Width >= dialog.MinimumSize.Width && label.MaximumSize.Width == Scaled(480, 0).Width,
                    $"自动尺寸对话框未同步缩放 {dialog.Size} / {dialog.MinimumSize} / {label.MaximumSize}");
                CheckLayout(dialog);
            }));
        }

        test("chrome-dwm-region-policy-and-nonclient", () =>
        {
            Require(!ChromeForm.UsesNativeDwmCorners(19045, false) && ChromeForm.UsesNativeDwmCorners(22631, false) &&
                !ChromeForm.UsesNativeDwmCorners(22631, true) && ChromeForm.UsesNativeDwmCorners(22000, false),
                "Win10、Win11 或离线圆角策略错误");
            using var form = new ChromeForm(resizable: true);
            form.PrepareOfflinePreview();
            form.Show();
            Require((Style(form, -16) & 0xC0000) == 0xC0000 && (Style(form, -20) & 0x08000000) != 0 &&
                form.Opacity == 0 && !form.ShowInTaskbar, $"系统菜单、可调整框架或离线样式缺失 {Style(form, -16):X}/{Style(form, -20):X} {form.Opacity} {form.ShowInTaskbar}");
            foreach (int active in new[] { 1, 0, 1, 0 })
            {
                Require(SendMessage(form.Handle, 0x86, active, 0) == 1 && form.CaptionActive == (active != 0),
                    "未接管 WM_NCACTIVATE");
                Require(SendMessage(form.Handle, 0x85, 1, 0) == 0 && form.ClientSize == form.Size, "WM_NCPAINT 未被拦截");
            }
        });

        test("chrome-restored-anchor-and-negative-lparam", () =>
        {
            using var form = new ChromeForm(resizable: true, minimize: true) { Width = 1240 };
            form.PrepareOfflinePreview();
            int low = UiTheme.ScaleLogical(form, 7) + UiTheme.ScaleLogical(form, 12);
            int high = form.Width - UiTheme.ScaleLogical(form, 8) - 3 * UiTheme.ScaleLogical(form, 46) - UiTheme.ScaleLogical(form, 16);
            Require(form.RestoreDragOffset(0) == low && form.RestoreDragOffset(.5) == 620 &&
                form.RestoreDragOffset(2370d / 2560) == high, "拖拽还原后鼠标落在按钮或边缘");
            Require((nuint)ChromeForm.PackScreenPoint(new(-2, -3)) == 0xfffdfffeU, "负屏幕坐标发生符号扩展");
        });

        test("chrome-caption-accessibility-drag-minimize", () =>
        {
            using var form = new ChromeForm(resizable: true, minimize: true) { Size = new(530, 370) };
            form.PrepareOfflinePreview();
            var content = new Panel();
            form.Controls.Add(content);
            form.Show();
            var tree = form.AccessibilityObject;
            var min = tree.GetChild(0)!;
            var max = tree.GetChild(1)!;
            var close = tree.GetChild(2)!;
            Require(tree.GetChildCount() == 4 && tree.GetChild(3) == content.AccessibilityObject &&
                min.Name == "最小化" && max.Name == "最大化" && close.Name == "关闭" &&
                close.Role == AccessibleRole.PushButton && tree.HitTest(close.Bounds.Left + 1, close.Bounds.Top + 1) == close,
                "标题栏无障碍名称、角色或命中错误");
            nint Center(AccessibleObject button) => ChromeForm.PackScreenPoint(form.PointToClient(
                new Point(button.Bounds.Left + button.Bounds.Width / 2, button.Bounds.Top + button.Bounds.Height / 2)));
            SendMessage(form.Handle, 0x201, 1, Center(close));
            Require(form.HasHotButton && close.State == AccessibleStates.Pressed, "未捕获关闭按钮按下");
            SendMessage(form.Handle, 0x200, 1, Center(max));
            Require(!form.HasHotButton, "按住关闭拖离后误亮邻键");
            SendMessage(form.Handle, 0x202, 0, Center(max));
            Require(form.Visible && form.WindowState == FormWindowState.Normal, "跨按钮释放时误触");
            var normal = form.Size;
            min.DoDefaultAction();
            Require(form.WindowState == FormWindowState.Minimized, "最小化按钮失效");
            form.WindowState = FormWindowState.Normal;
            Require(form.WindowState == FormWindowState.Normal && form.Size == normal && form.Region != null, "最小化后未正确还原");
            Require(GetActiveWindow() != form.Handle, "最小化还原时激活了离线窗体");
            max.DoDefaultAction();
            Require(form.WindowState == FormWindowState.Maximized && max.Name == "还原", "最大化后无障碍名称未切换");
            max.DoDefaultAction();
            Require(form.WindowState == FormWindowState.Normal && max.Name == "最大化", "还原操作失效");
            close.DoDefaultAction();
            Require(!form.Visible, "无障碍关闭操作失效");
        });

        test("chrome-disconnected-screen-maximized", () =>
        {
            Rectangle primary = new(0, 0, 1920, 1040), detached = new(-2560, -160, 2560, 1440);
            Rectangle normal = new(100, 100, 1240, 840), lost = new(-2060, 0, 1240, 840);
            var minimum = new Size(1080, 740);
            Require(MainForm.ComputeSafeVisibleBounds(lost, minimum, [primary, detached], primary, detached) == null,
                "误移动仍连接的副屏窗口");
            foreach (var (restore, bounds) in new[] { (lost, primary), (normal, detached), (lost, detached) })
                Require(MainForm.ComputeSafeVisibleBounds(restore, minimum, [primary], primary, bounds) is { } adjusted &&
                    primary.Contains(adjusted) && adjusted.Size == normal.Size, "未检查最大化和还原位置");
            using var form = new MainForm(isRenderPreview: true);
            form.Show();
            form.Location = new Point(-30000, -30000);
            form.WindowState = FormWindowState.Maximized;
            var work = Screen.PrimaryScreen!.WorkingArea;
            form.EnsureVisibleOnAnyScreen([work], work);
            Require(form.WindowState == FormWindowState.Maximized && form.RestoreBounds.IntersectsWith(work), "断屏后还原坐标仍在屏外");
            form.WindowState = FormWindowState.Normal;
            Require(form.Bounds.IntersectsWith(work) && GetActiveWindow() != form.Handle, "取消最大化后落在屏外或激活了离线窗体");
        });

        foreach (var (edge, monitor, work, expected) in new (string, Rectangle, Rectangle, Rectangle)[]
        {
            ("bottom", new(0, 0, 2560, 1440), new(0, 0, 2560, 1400), new(0, 0, 2560, 1400)),
            ("negative-top", new(0, -1080, 1920, 1080), new(0, -1032, 1920, 1032), new(0, 48, 1920, 1032)),
            ("negative-left", new(-1920, -200, 1920, 1080), new(-1856, -200, 1856, 1080), new(64, 0, 1856, 1080)),
            ("right", new(1920, 120, 1600, 900), new(1920, 120, 1520, 900), new(0, 0, 1520, 900)),
            ("auto-hide", new(-2560, 160, 2560, 1440), new(-2560, 160, 2560, 1440), new(0, 0, 2560, 1440))
        })
        {
            test("chrome-maximize-" + edge, () =>
                Require(ChromeForm.MaximizeBounds(monitor, work) == expected, "错误的工作区偏移或尺寸"));
            test("chrome-tray-position-" + edge, () =>
            {
                foreach (int x in new[] { monitor.Left, monitor.Left + monitor.Width / 2, monitor.Right - 1 })
                foreach (int y in new[] { monitor.Top, monitor.Top + monitor.Height / 2, monitor.Bottom - 1 })
                {
                    var preferred = new Size(480, 666);
                    var rect = TrayPopupMenu.CalculateBounds(new Point(x, y), preferred, work, 9);
                    Require(work.Contains(rect) && rect.Size == preferred, $"弹出菜单未落在工作区内 {work} {rect}");
                    Require(TrayPopupMenu.CalculateBounds(new Point(x, y), new Size(4096, 4096), work) == work, "超大菜单未适配工作区");
                }
            });
        }

        foreach (var (state, resize, maximized) in new[] { ("normal", true, false), ("maximized", true, true), ("fixed", false, false) })
        {
            test("chrome-hittest-" + state, () =>
            {
                foreach (var (x, y, normal, fixedHit) in new[]
                {
                    (0, 0, 13, 2), (200, 3, 12, 2), (799, 4, 14, 1), (2, 300, 10, 1),
                    (794, 300, 11, 1), (4, 594, 16, 1), (400, 599, 15, 1), (799, 599, 17, 1),
                    (160, 20, 2, 2), (690, 25, 1, 1), (10, 49, 1, 1), (400, 400, 1, 1)
                })
                {
                    var hit = ChromeForm.HitTest(new(800, 600), new(x, y), 7, 49, 650, resize, maximized);
                    Require(hit == (resize && !maximized ? normal : fixedHit), $"命中错误 {x},{y} => {hit}");
                }
            });
        }

        test("chrome-native-caption-maximize-restore", () =>
        {
            using var form = new ChromeForm(resizable: true, minimize: true) { Size = new(530, 370) };
            form.PrepareOfflinePreview();
            form.Show();
            int NativeHit(int x, int y)
            {
                var point = form.PointToScreen(new Point(x, y));
                return (int)SendMessage(form.Handle, 0x84, 0, ChromeForm.PackScreenPoint(point));
            }
            int mid = form.CaptionHeight / 2;
            Require(NativeHit(1, mid) == ChromeForm.HTLEFT && NativeHit(45, mid) == ChromeForm.HTCAPTION &&
                NativeHit(form.Width - 24, mid) == ChromeForm.HTCLIENT, "负坐标标题栏命中错误");
            // Give Windows an unambiguous monitor for native maximization. A completely
            // off-screen HWND can be moved to the primary display by the window manager.
            foreach (var screen in Screen.AllScreens)
            {
                var area = screen.WorkingArea;
                form.Location = new Point(area.Left + 10, area.Top + 10);
                var normalSize = form.Size;
                SendMessage(form.Handle, 0xA3 /* WM_NCLBUTTONDBLCLK */, ChromeForm.HTCAPTION, 0);
                Require(form.WindowState == FormWindowState.Maximized && form.Region == null, "实际最大化未切换为直角");
                Require(GetActiveWindow() != form.Handle, "离线最大化测试不应激活窗口");
                Rectangle work = Screen.FromHandle(form.Handle).WorkingArea;
                Require(work == area && work == form.Bounds, $"实际最大化偏差 {form.Left - work.Left},{form.Top - work.Top} 尺寸差 {form.Width - work.Width},{form.Height - work.Height}");
                Require(NativeHit(1, mid) == ChromeForm.HTCAPTION, "最大化后仍可拖动左侧调整尺寸");
                // WM_PRINT writes RGB without guaranteeing the destination alpha channel.
                using var caption = new Bitmap(form.ClientSize.Width, form.CaptionHeight, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                form.DrawToBitmap(caption, new Rectangle(Point.Empty, caption.Size));
                int surface = UiTheme.Blend(UiTheme.Background, UiTheme.Card, .52F).ToArgb();
                int left = caption.GetPixel(0, mid).ToArgb(), right = caption.GetPixel(caption.Width - 1, mid).ToArgb();
                Require(left == surface && right == surface,
                    $"最大化标题栏边缘色错误，左 {left:X8}，右 {right:X8}，预期 {surface:X8}");
                SendMessage(form.Handle, 0xA3, ChromeForm.HTCAPTION, 0);
                Require(GetActiveWindow() != form.Handle, "离线还原测试不应激活窗口");
                Require(form.WindowState == FormWindowState.Normal && form.Region != null && form.Size == normalSize, $"实际还原状态 {form.WindowState}, 圆角 {form.Region != null}, 尺寸差 {form.Width-normalSize.Width},{form.Height-normalSize.Height}");
            }
        });

        test("chrome-native-dialog-caption-close", () =>
        {
            using var dialog = VaultDialog.CreatePreview();
            dialog.PrepareOfflinePreview();
            dialog.Show();
            int y = dialog.CaptionHeight / 2;
            int x = dialog.Width - UiTheme.ScaleLogical(dialog, 30);
            SendMessage(dialog.Handle, 0xA3, ChromeForm.HTCAPTION, 0);
            Require(dialog.WindowState == FormWindowState.Normal, "固定对话框不允许最大化");
            SendMessage(dialog.Handle, 0x201 /* WM_LBUTTONDOWN */, 1, (y << 16) | x);
            SendMessage(dialog.Handle, 0x202 /* WM_LBUTTONUP */, 0, (y << 16) | x);
            Require(!dialog.Visible, "标题栏关闭按钮未生效");
        });

        test("chrome-region-release-and-gdi", () =>
        {
            var form = new ChromeForm(resizable: true) { Size = new(660, 450) };
            using (form)
            {
                form.PrepareOfflinePreview();
                form.Show();
                Require(form.FormBorderStyle == FormBorderStyle.None && form.Size == form.ClientSize, "有系统边框");
                Require(form.Region is { } clip && !clip.IsVisible(0, 0) && clip.IsVisible(100, 0), "圆角区域错误");
                void Cycle(int i)
                {
                    var before = form.Region!;
                    form.Width = 680 + i % 2;
                    Require(Disposed(before), "调整尺寸时未释放旧区域");
                    var restored = form.Region!;
                    form.UpdateOutline(true);
                    Require(form.Region is null && Disposed(restored), "最大化未清除并释放区域");
                    form.UpdateOutline(false);
                    Require(form.Region is { } r && !r.IsVisible(0, 0), "还原未重建圆角");
                }
                for (int i = 0; i < 6; i++) Cycle(i);
                uint start = GdiCount();
                for (int i = 0; i < 150; i++) Cycle(i);
                uint end = GdiCount();
                Require(start > 0 && end <= start, $"窗体 GDI 对象数 {start} → {end}");
                var final = form.Region!;
                form.Dispose();
                Require(Disposed(final), "销毁窗口未释放最后一个区域");
            }
        });

        foreach (bool useRegion in new[] { true, false })
        test(useRegion ? "chrome-png-alpha-matches-region" : "chrome-png-alpha-without-region", () =>
        {
            using var menu = new TrayPopupMenu();
            menu.PrepareOfflinePreview();
            string file = Path.Combine(Path.GetTempPath(), $"dlv-outline-{Guid.NewGuid():N}.png");
            try
            {
                _ = menu.Handle;
                if (!useRegion) menu.Region = null;
                menu.SavePreviewPng(file);
                Require((menu.Region != null) == useRegion, "未使用预期的 PNG 裁剪路径");
                using var bitmap = new Bitmap(file);
                Require(bitmap.Size == menu.ClientSize, "PNG 尺寸不匹配");
                foreach (int x in new[] { 0, bitmap.Width / 2, bitmap.Width - 1 })
                foreach (int y in new[] { 0, bitmap.Height / 2, bitmap.Height - 1 })
                {
                    bool corner = x != bitmap.Width / 2 && y != bitmap.Height / 2;
                    Require((bitmap.GetPixel(x, y).A == 0) == corner, "圆角透明像素或直边错误");
                }
            }
            finally { File.Delete(file); }
        });

        test("chrome-tray-disabled-cancelmode-and-foreground-fallback", () =>
        {
            using var menu = new TrayPopupMenu();
            menu.PrepareOfflinePreview();
            menu.Enabled = false;
            menu.ShowAt(Point.Empty);
            Require(!menu.Visible && !menu.FallbackRunning, "禁用状态仍弹出菜单");
            menu.Enabled = true;
            Require((Style(menu, -20) & 0x08000080) == 0x08000080 && menu.AutoScaleMode == AutoScaleMode.None,
                "托盘菜单缺少工具窗或离线样式");
            EnableWindow(menu.Handle, false); // Simulate WinForms' native modal loop, independently of Enabled.
            menu.ShowAt(Point.Empty);
            Require(menu.Enabled && !menu.Visible && !menu.FallbackRunning, "WS_DISABLED 下仍弹出菜单");
            EnableWindow(menu.Handle, true);
            void Open()
            {
                menu.ShowAt(Point.Empty);
                Require(menu.Visible && menu.FallbackRunning && menu.Opacity == 0, "无法取得前台时未启用兜底");
            }
            void Closed() => Require(!menu.Visible && !menu.FallbackRunning, "菜单或兜底计时器未关闭");
            Open();
            menu.CheckFallback(0, false);
            Require(menu.Visible && menu.FallbackRunning, "未发生外部操作时过早退出");
            menu.CheckFallback(0, true);
            Closed();
            Open();
            menu.CheckFallback(1, false);
            Closed();
            Open();
            menu.CheckFallback(menu.Handle, false);
            Require(menu.Visible && !menu.FallbackRunning, "取得前台后仍轮询");
            menu.Dismiss();
            Open();
            SendMessage(menu.Handle, 0x001F, 0, 0);
            Closed();
            Open();
            menu.Hide();
            Closed();
            Open();
            menu.Dispose();
            Require(!menu.FallbackRunning, "销毁后仍轮询");
        });

        test("chrome-dpi-change-fonts-and-geometry", () =>
        {
            using var form = new ChromeForm(resizable: true) { Size = new(540, 380) };
            var label = UiTheme.MakeLabel("跨屏字体", UiTheme.SmallBold, UiTheme.Text);
            form.Controls.Add(label);
            form.PrepareOfflinePreview();
            form.Show();
            using var menu = new TrayPopupMenu();
            menu.PrepareOfflinePreview();
            menu.Show();
            int initial = form.DeviceDpi;
            int target = initial == 144 ? 96 : 144;
            var first = UiTheme.For(form).SmallBold;
            foreach (int dpi in new[] { target, initial })
            {
                SendDpiChange(form, dpi);
                SendDpiChange(menu, dpi);
                var fonts = UiTheme.ForDpi(dpi);
                Require(form.DeviceDpi == dpi && form.Padding.Top == form.CaptionHeight &&
                    form.CaptionHeight == (int)Math.Round(49 * dpi / 96d), "DPI 变更后标题和间距未同步");
                Require(Math.Abs(fonts.SmallBold.Size / first.Size - dpi / (float)initial) < .001F &&
                    label.Font.Equals(fonts.SmallBold) && form.Font.Equals(fonts.Body), "控件字体未跟随目标屏 DPI");
                Require(menu.DeviceDpi == dpi && menu.Font.Equals(fonts.Body) &&
                    menu.Width == UiTheme.ScaleLogical(menu, 320), "托盘字体或宽度未跟随目标屏 DPI");
            }
            Require(ReferenceEquals(first, UiTheme.For(form).SmallBold), "跨屏返回时未复用缓存字体");
        });

        test("chrome-tray-status-disabled-and-keyboard", () =>
        {
            using var menu = new TrayPopupMenu();
            VaultCommand? invoked = null;
            menu.CommandInvoked += command => invoked = command;
            menu.UpdateStatus(18, 2, 1, "Ctrl+Alt+R", false);
            Require(menu.StatusText.Contains("已记忆 18 窗") && menu.StatusText.Contains("漂移 2") &&
                menu.StatusText.Contains("异常 1") && !menu.IsItemEnabled(VaultCommand.Undo), "菜单状态头或撤回状态错误");
            menu.SetHighlight(VaultCommand.Restore);
            menu.HandleMenuKey(Keys.Down);
            Require(menu.Highlighted == VaultCommand.Rescue, "没有跳过禁用项");
            menu.HandleMenuKey(Keys.Enter);
            Require(invoked == VaultCommand.Rescue && menu.Highlighted == null, "回车未执行菜单命令");
            menu.UpdateStatus(9, 0, 0, null, true, enabled: false);
            Require(menu.StatusText.Contains("暂停") && menu.CanUndo && menu.RescueShortcut == "未设快捷键", "暂停状态未同步");
            menu.SetHighlight(VaultCommand.Undo);
            menu.UpdateStatus(9, 0, 0, "Ctrl+R", false, quiet: true);
            Require(menu.Highlighted == null && menu.StatusText.Contains("静默"), "撤回失效时仍选中");
            menu.HandleMenuKey(Keys.Up);
            Require(menu.Highlighted == VaultCommand.Exit, "方向键循环错误");
            menu.HandleMenuKey(Keys.Escape);
            Require(menu.Highlighted == null && invoked == VaultCommand.Rescue, "Esc 未取消");
        });

        test("chrome-tray-create-show-paint-dismiss-dispose-gdi", () =>
        {
            static void Cycle()
            {
                using var menu = new TrayPopupMenu();
                menu.PrepareOfflinePreview();
                menu.UpdateStatus(12, 1, 2, "Ctrl+R", false);
                menu.Show();
                menu.SetHighlight(VaultCommand.Capture);
                using var bitmap = new Bitmap(menu.Width, menu.Height);
                menu.DrawToBitmap(bitmap, menu.ClientRectangle);
                Require(menu.Visible && menu.Region is not null, "托盘菜单未显示");
                menu.HandleMenuKey(Keys.Escape);
                Require(!menu.Visible, "托盘菜单未关闭");
            }
            for (int i = 0; i < 4; i++) Cycle();
            uint start = GdiCount();
            for (int i = 0; i < 32; i++) Cycle();
            uint end = GdiCount();
            Require(start > 0 && end <= start, $"菜单 GDI 对象数 {start} → {end}");
        });

        foreach (float scale in new[] { 1F, 1.5F })
        {
            test($"chrome-tray-hotkey-and-lock-{scale * 100}", () => AtScale(scale, () =>
            {
                using var menu = new TrayPopupMenu();
                menu.PrepareOfflinePreview();
                const string shortcut = "Ctrl+Alt+Shift+R";
                menu.UpdateStatus(3, 2, 2, shortcut, false);
                int initialWidth = menu.BadgeBounds.Width;
                Require(menu.ShortcutColor == UiTheme.TextMuted && menu.RescueShortcut == shortcut, "正常快捷键错误");
                foreach (var (status, hint, color) in new[] { (HotkeyStatus.Conflict, "冲突", UiTheme.Danger),
                    (HotkeyStatus.Error, "失败", UiTheme.Amber), (HotkeyStatus.Registered, shortcut, UiTheme.TextMuted) })
                {
                    menu.UpdateStatus(3, 2, 2, shortcut, false, quiet: true, hotkeyStatus: status, displayOffOrLocked: true);
                    Require(menu.GuardState == "息屏或锁屏中" && menu.RescueShortcut.Contains(hint) &&
                        menu.ShortcutColor == color, "锁屏或冲突状态未同步");
                    static int Width(string text, Font font) => TextRenderer.MeasureText(text, font, Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
                    var fonts = UiTheme.For(menu);
                    Require(menu.BadgeBounds.Width > initialWidth && menu.TitleBounds.Right < menu.BadgeBounds.Left &&
                        menu.TitleBounds.Width >= Width(menu.Text, fonts.Subheading) &&
                        menu.BadgeTextBounds.Width >= Width(menu.GuardState, fonts.SmallBold) &&
                        menu.ShortcutBounds.Width >= Width(menu.RescueShortcut, fonts.Small), "状态胶囊、标题或快捷键截断");
                }
            }));

            test($"chrome-tray-dialog-scale-{scale * 100}", () => AtScale(scale, () =>
            {
                using var menu = new TrayPopupMenu();
                menu.PrepareOfflinePreview();
                Rectangle previous = Rectangle.Empty;
                foreach (var command in Enum.GetValues<VaultCommand>())
                {
                    Rectangle row = menu.GetItemBounds(command);
                    Require(menu.ClientRectangle.Contains(row) && row.Top >= previous.Bottom &&
                        row.Height >= UiTheme.Body.Height, $"菜单项超界 {command}");
                    previous = row;
                }
                using var dialog = VaultDialog.CreatePreview();
                dialog.PrepareOfflinePreview();
                dialog.Show();
                Require(dialog.CaptionHeight == UiTheme.ScaleLogical(dialog, 45) &&
                    dialog.Padding.Top == dialog.CaptionHeight && dialog.CornerRadius == UiTheme.ScaleLogical(dialog, 13),
                    "对话框标题栏或圆角未按比例缩放");
                CheckLayout(dialog);
            }));

            test($"chrome-input-progress-and-confirmations-{scale * 100}", () => AtScale(scale, () =>
            {
                static void Verify(ChromeForm window)
                {
                    using (window)
                    {
                        window.PrepareOfflinePreview();
                        window.Show();
                        Require(window.FormBorderStyle == FormBorderStyle.None && window.Region != null &&
                            !window.MinimizeBox && !window.MaximizeBox, "固定窗口外框不正确");
                        CheckLayout(window);
                    }
                }

                Verify(new UiTheme.PromptForm("保存当前布局", "给这份布局起个名字", "双屏工作区", 120, false));
                Verify(CollectionDialog.OperationWindow.CreatePreview());
                var time = DateTimeOffset.UnixEpoch;
                Verify(new CollectionDialog.UndoConfirmDialog(new UndoSummary("example", "双屏工作区", time, "示例文件夹", "示例清单", 3, 7)));
                Verify(new CollectionDialog.ResumeConfirmDialog(new PendingCollectionOperation("example", "双屏工作区",
                    "rolling-back", time, "示例文件夹", "示例清单", 3, null)));
            }));

            foreach (var (name, create) in new (string, Func<ChromeForm>)[]
                { ("collection", CollectionDialog.CreatePreview), ("history", HistoricalRecovery.CreatePreview) })
                test($"chrome-layout-{name}-{scale * 100}", () => AtScale(scale, () =>
                {
                    using var form = create();
                    form.Show();
                    CheckLayout(form);
                    foreach (var tabs in Descendants(form).OfType<DarkTabs>())
                    {
                        tabs.SelectedIndex = 1;
                        CheckLayout(form);
                    }
                }));

            test($"chrome-layout-and-four-guard-pages-{scale * 100}", () => AtScale(scale, () =>
            {
                using var form = new MainForm(isRenderPreview: true);
                form.Show();
                Require(form.CaptionHeight == form.Padding.Top && form.CaptionHeight == UiTheme.ScaleLogical(form, 49),
                    "主窗标题未缩放");
                var normal = form.Size;
                var minimum = new Size(UiTheme.ScaleLogical(form, 1080), UiTheme.ScaleLogical(form, 740));
                Require(form.MinimumSize == minimum && normal == new Size(UiTheme.ScaleLogical(form, 1240), UiTheme.ScaleLogical(form, 840)),
                    $"主窗 {normal} 或最小尺寸 {form.MinimumSize} 未独立缩放");
                foreach (var size in new[] { normal, minimum })
                {
                    form.Size = size == normal ? size : size - new Size(12, 12);
                    Require(form.Size == size, $"主窗未遵守最小尺寸限制 {form.Size} / {size}");
                    form.SelectWorkspaceTab(0);
                    CheckLayout(form);
                    form.SelectWorkspaceTab(1);
                    var panel = Descendants(form).OfType<WindowRescuePanel>().Single();
                    var summary = Descendants(form).OfType<GuardSummary>().SelectMany(s => s.Controls.OfType<Label>()).ToList();
                    foreach (var (text, color) in new[] { ("已记忆 3 个窗口", UiTheme.TextMuted), ("Ctrl+Alt+Shift+R", UiTheme.TextMuted),
                        ("漂移 2", UiTheme.Amber), ("异常 2", UiTheme.Danger) })
                        Require(summary.Any(label => label.Visible && label.Text == text && label.ForeColor == color), $"状态强调错误 {text}");
                    for (int i = 0; i < 4; i++)
                    {
                        panel.SelectSubTab(i);
                        Require(panel.ActiveSubTabIndex == i, "守护页未切换");
                        if (i is 0 or 3)
                            Require(Descendants(panel).OfType<Label>().Any(c => c.Visible && c.Text == "唤醒时还原手动改动" &&
                                c.ForeColor == UiTheme.TextMuted), "缺少锁定基线说明");
                        CheckLayout(form);
                    }
                }
            }));
        }
    }

    private static void VerifyUiaClient(bool destroy)
    {
        bool previous = Control.CheckForIllegalCrossThreadCalls;
        int illegalCalls = 0;
        void CountIllegalCalls(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            // COM may translate a thrown WinForms exception into an HRESULT.
            if (e.Exception is InvalidOperationException { TargetSite.Name: "get_Handle" })
                Interlocked.Increment(ref illegalCalls);
        }
        try
        {
            Control.CheckForIllegalCrossThreadCalls = true;
            AppDomain.CurrentDomain.FirstChanceException += CountIllegalCalls;
            using var form = new ChromeForm.UiaProbeForm { Size = new(560, 360) };
            form.PrepareOfflinePreview();
            form.Controls.Add(new Button { Text = "普通按钮" });
            form.Show();
            var handle = form.Handle;
            var ui = SynchronizationContext.Current as WindowsFormsSynchronizationContext
                ?? throw new InvalidOperationException("UIA 自测缺少 WinForms 同步上下文");
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                try
                {
                    Require(Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA, "UIA 客户端未运行在 MTA");
                    VerifyUiaButtons(handle, ui, form, destroy);
                    completion.SetResult();
                }
                catch (Exception e) { completion.SetException(e); }
            }) { IsBackground = true, Name = "Caption UIA client" };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            var client = completion.Task;
            long deadline = Environment.TickCount64 + 10000;
            // Pump COM calls and BeginInvoke on the HWND's STA, including during RCW release.
            while ((!client.IsCompleted || (client.IsCompletedSuccessfully && !destroy &&
                form.WindowState != FormWindowState.Maximized)) && Environment.TickCount64 < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(5);
            }
            Require(client.IsCompleted, "UIA 客户端超时");
            client.GetAwaiter().GetResult();
            Application.DoEvents();
            Require(illegalCalls == 0, $"UIA 引发 {illegalCalls} 次跨线程句柄访问异常");
            Require(form.CallbacksOnSta, "未在宿主 STA 收到全部 UIA 回调");
            Require(GetActiveWindow() != handle, "UIA 测试抢占激活");
            if (destroy)
                Require(form.IsDisposed && !form.IsHandleCreated && form.HandleCreations == 1, "UIA 访问重建了已销毁的 HWND");
            else
                Require(form.WindowState == FormWindowState.Maximized && form.InvokeObserved, "未在 STA 调用 UIA 最大化");
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= CountIllegalCalls;
            Control.CheckForIllegalCrossThreadCalls = previous;
        }
    }

    private static void VerifyUiaButtons(nint handle, WindowsFormsSynchronizationContext ui, ChromeForm.UiaProbeForm form, bool destroy)
    {
        const int TreeScopeChildren = 2, BoundingRectanglePropertyId = 30001, ControlTypePropertyId = 30003, NamePropertyId = 30005;
        const int IsOffscreenPropertyId = 30022, ButtonControlTypeId = 50000, InvokePatternId = 10000;

        // All client RCWs, including those kept across DestroyHandle and Dispose, stay on this MTA.
        var references = new Stack<object>();
        T Track<T>(T reference) where T : class
        {
            references.Push(reference);
            return reference;
        }
        try
        {
            var client = Track((IUIAutomation)new CUIAutomation());
            var root = Track(client.ElementFromHandle(handle));
            var children = Track(root.FindAll(TreeScopeChildren, Track(client.CreateTrueCondition())));
            var buttons = new Dictionary<string, (IUIAutomationElement Element, IUIAutomationInvokePattern Pattern, Point Center)>();
            var runtimeIds = new List<int[]> { root.GetRuntimeId() };
            for (int i = 0, count = children.GetLength(); i < count; i++)
            {
                var child = Track(children.GetElement(i));
                if (child.GetCurrentPropertyValue(ControlTypePropertyId) is ButtonControlTypeId &&
                    child.GetCurrentPropertyValue(NamePropertyId) is string name &&
                    child.GetCurrentPattern(InvokePatternId) is IUIAutomationInvokePattern invoke)
                {
                    Track(invoke);
                    var center = Point.Empty;
                    if (name is "最小化" or "最大化" or "关闭")
                    {
                        var rect = child.GetCurrentPropertyValue(BoundingRectanglePropertyId) as double[];
                        Require(rect is { Length: 4 } && rect[2] > 0 && rect[3] > 0 &&
                            child.GetCurrentPropertyValue(IsOffscreenPropertyId) is false, $"UIA 标题栏按钮 {name} 的边界或状态无效");
                        center = new Point((int)(rect![0] + rect[2] / 2), (int)(rect[1] + rect[3] / 2));
                        Require(!SystemInformation.VirtualScreen.Contains(center), "UIA 测试点应在真实屏幕之外");
                        int hr = client.ElementFromPoint(center, out var hit);
                        if (hit != null) Track(hit);
                        Require(hr == 0 && hit != null && client.CompareElements(child, hit), $"UIA 命中 {name} 失败 0x{hr:X8}");
                        runtimeIds.Add(child.GetRuntimeId());
                    }
                    buttons.Add(name, (child, invoke, center));
                }
            }
            foreach (string name in new[] { "普通按钮", "最小化", "最大化", "关闭" })
                Require(buttons.ContainsKey(name), $"UIA 客户端无法调用 {name}");
            if (!destroy)
            {
                buttons["最大化"].Pattern.Invoke();
                return;
            }

            Action? checkStale = null;
            ui.Send(_ => checkStale = form.DestroyAndCheckProviders(), null);
            foreach (bool dispose in new[] { false, true })
            {
                if (dispose) ui.Send(_ => form.Dispose(), null);
                checkStale!();
                ExpectDisconnected(() => root.GetCurrentPropertyValue(NamePropertyId));
                foreach (string name in new[] { "最小化", "最大化", "关闭" })
                {
                    var (element, pattern, center) = buttons[name];
                    foreach (int property in new[] { BoundingRectanglePropertyId, IsOffscreenPropertyId, NamePropertyId })
                        ExpectDisconnected(() => element.GetCurrentPropertyValue(property));
                    ExpectDisconnected(pattern.Invoke);
                    int hr = client.ElementFromPoint(center, out var hit);
                    if (hit != null) Track(hit);
                    // The desktop can replace the removed HWND at the same physical point.
                    var hitId = hit?.GetRuntimeId();
                    Require(hr == ElementNotAvailable || (hr == 0 && (hitId == null || !runtimeIds.Any(id => id.SequenceEqual(hitId)))),
                        $"销毁后 UIA 仍命中 {name} 0x{hr:X8}");
                }
            }
        }
        finally
        {
            foreach (var reference in references) Marshal.ReleaseComObject(reference);
        }
    }

    private const int ElementNotAvailable = unchecked((int)0x80040201);
    private static void ExpectDisconnected(Action query)
    {
        try { query(); }
        catch (COMException e) when (e.HResult == ElementNotAvailable) { return; }
        throw new InvalidOperationException("已断开的 UIA 元素仍可访问");
    }

    // UIAutomationClient.h, in IUnknown vtable order. Unused methods reserve slots only.
    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")]
    private class CUIAutomation { }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        [return: MarshalAs(UnmanagedType.Bool)]
        bool CompareElements(IUIAutomationElement first, IUIAutomationElement second);
        void CompareRuntimeIds();
        void GetRootElement();
        IUIAutomationElement ElementFromHandle(nint hwnd);
        [PreserveSig] int ElementFromPoint(Point point, out IUIAutomationElement? element);
        void GetFocusedElement();
        void GetRootElementBuildCache();
        void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache();
        void GetFocusedElementBuildCache();
        void CreateTreeWalker();
        void GetControlViewWalker();
        void GetContentViewWalker();
        void GetRawViewWalker();
        void GetRawViewCondition();
        void GetControlViewCondition();
        void GetContentViewCondition();
        void CreateCacheRequest();
        IUIAutomationCondition CreateTrueCondition();
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
        int[] GetRuntimeId();
        void FindFirst();
        IUIAutomationElementArray FindAll(int scope, IUIAutomationCondition condition);
        void FindFirstBuildCache();
        void FindAllBuildCache();
        void BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)] object? GetCurrentPropertyValue(int propertyId);
        void GetCurrentPropertyValueEx();
        void GetCachedPropertyValue();
        void GetCachedPropertyValueEx();
        void GetCurrentPatternAs();
        void GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)] object? GetCurrentPattern(int patternId);
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        int GetLength();
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationInvokePattern
    {
        void Invoke();
    }

    private static void CheckLayout(Form form)
    {
        form.PerformLayout();
        var errors = new List<string>();
        foreach (Control child in Descendants(form).Where(c => c.Visible))
        {
            var parent = child.Parent!;
            if (!parent.ClientRectangle.Contains(child.Bounds) || child.Width <= 0 || child.Height <= 0)
                errors.Add($"{child.GetType().Name}「{child.Text}」{child.Bounds} 超出 {parent.GetType().Name} {parent.ClientSize}");
            if (parent is TableLayoutPanel or FlowLayoutPanel)
            {
                foreach (var sibling in parent.Controls.Cast<Control>().TakeWhile(c => c != child))
                    if (sibling.Visible && child.Bounds.IntersectsWith(sibling.Bounds))
                        errors.Add($"控件重叠 {child.Text} / {sibling.Text}");
            }
            if (child is VaultButton or ToggleSwitch or TopNavTab)
            {
                var size = TextRenderer.MeasureText(child.Text, child.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                int extra = child is ToggleSwitch ? UiTheme.ScaleLogical(child, 46) : 0;
                if (child.Width < size.Width + extra || child.Height < size.Height)
                    errors.Add($"文字超界 {child.Text} {child.Size} < {size} + {extra}");
            }
            if (child is Label { AutoSize: true } label && label.GetPreferredSize(new Size(label.Width, 0)).Height > label.Height)
                errors.Add($"标签高度不足 {label.Text}");
            if (child is Label { AutoSize: false, Text.Length: > 0 } fixedLabel)
            {
                int width = Math.Max(1, fixedLabel.ClientSize.Width - fixedLabel.Padding.Horizontal);
                int height = TextRenderer.MeasureText(fixedLabel.Text, fixedLabel.Font, new Size(width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + fixedLabel.Padding.Vertical;
                if (height > fixedLabel.ClientSize.Height)
                    errors.Add($"固定标签高度不足 {fixedLabel.Text} {fixedLabel.ClientSize} < {height}");
            }
            if (child is ListView list && list.Columns.Cast<ColumnHeader>().Sum(c => c.Width) > list.ClientSize.Width)
                errors.Add($"列表列宽超界 {list.Columns[0].Text}");
            if (child is ScrollableControl scroll && scroll.HorizontalScroll.Visible)
                errors.Add($"横向滚动条 {child.GetType().Name}");
        }
        Require(errors.Count == 0, string.Join("\n", errors));
    }

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (Control nested in Descendants(child)) yield return nested;
        }
    }

    private static bool Disposed(Region region)
    {
        try { region.IsVisible(1, 1); return false; }
        catch (ArgumentException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    private static void AtScale(float scale, Action action)
    {
        float previous = UiTheme.PreviewScale;
        try { UiTheme.SetPreviewScaleForRender(scale); action(); }
        finally { UiTheme.SetPreviewScaleForRender(previous); }
    }

    // SW_MAXIMIZE/SW_RESTORE explicitly activate even a WS_EX_NOACTIVATE HWND.
    // Veto HCBT_ACTIVATE only on this synchronous self-test thread. Never install
    // a desktop-wide hook or switch focus back to a user's foreground window.
    private sealed class TestThreadActivationGuard : IDisposable
    {
        private delegate nint HookProc(int code, nint wParam, nint lParam);
        private static readonly HookProc Callback = (code, w, l) =>
            code == 5 /* HCBT_ACTIVATE */ ? 1 : CallNextHookEx(0, code, w, l);
        private readonly nint hook;

        internal TestThreadActivationGuard()
        {
            hook = SetWindowsHookExW(5 /* WH_CBT */, Callback, 0, GetCurrentThreadId());
            if (hook == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }

        public void Dispose() => UnhookWindowsHookEx(hook);

        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
        [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(nint hook);
    }

    private sealed class DpiProbeForm : ChromeForm
    {
        internal void Recreate() => RecreateHandle();
    }

    private static void SendDpiChange(Form form, int dpi)
    {
        var bounds = form.Bounds;
        var rect = new[] { bounds.Left, bounds.Top, bounds.Left + bounds.Width * dpi / form.DeviceDpi,
            bounds.Top + bounds.Height * dpi / form.DeviceDpi };
        nint memory = Marshal.AllocHGlobal(sizeof(int) * rect.Length);
        try
        {
            Marshal.Copy(rect, 0, memory, rect.Length);
            SendMessage(form.Handle, 0x02E0 /* WM_DPICHANGED */, (dpi << 16) | dpi, memory);
        }
        finally { Marshal.FreeHGlobal(memory); }
    }

    private static nint Style(Form form, int index) => IntPtr.Size == 8 ?
        GetWindowLongPtr(form.Handle, index) : GetWindowLong32(form.Handle, index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(nint hwnd, int index);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(nint hwnd, bool enable);
    [DllImport("user32.dll")] private static extern nint GetActiveWindow();
    private static uint GdiCount() => GetGuiResources(GetCurrentProcess(), 0);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flag);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

// Keep access to the actual private COM objects local to this offline probe.
internal partial class ChromeForm
{
    internal sealed class UiaProbeForm : ChromeForm
    {
        private readonly int uiThreadId = Thread.CurrentThread.ManagedThreadId;
        private readonly HashSet<string> calls = [];
        private int wrongThread;
        internal int HandleCreations { get; private set; }
        internal bool CallbacksOnSta => wrongThread == 0 && calls.Contains(nameof(CaptionProvider.Navigate)) &&
            calls.Contains(nameof(CaptionProvider.ElementProviderFromPoint)) && calls.Contains(nameof(ButtonProvider.GetPropertyValue)) &&
            calls.Contains(nameof(ButtonProvider.GetPatternProvider)) && calls.Contains(nameof(ButtonProvider.BoundingRectangle));
        internal bool InvokeObserved => calls.Contains(nameof(ButtonProvider.Invoke));

        internal UiaProbeForm() : base(resizable: true, minimize: true)
        {
            observeProviderCall = member =>
            {
                if (Thread.CurrentThread.ManagedThreadId != uiThreadId ||
                    Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                    Interlocked.Increment(ref wrongThread);
                else calls.Add(member);
            };
        }

        protected override void CreateHandle()
        {
            HandleCreations++;
            ChromeUiVerification.Require(Thread.CurrentThread.ManagedThreadId == uiThreadId &&
                Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "非 UI 线程试图创建 HWND");
            base.CreateHandle();
        }

        internal Action DestroyAndCheckProviders()
        {
            var root = captionProvider ?? throw new InvalidOperationException("未创建标题栏 Provider");
            var buttons = Enumerable.Range(0, 3).Select(i => root.At(i)!).ToArray();
            var items = Enumerable.Range(0, 3).Select(i => AccessibilityObject.GetChild(i)!).ToArray();
            var point = items[1].Bounds.Location;
            ChromeUiVerification.Require(CallbacksOnSta && (int)root.ProviderOptions == 0x22 &&
                buttons.All(b => (int)b.ProviderOptions == 0x22), "UIA 未使用 STA COM 封送");
            var disconnected = new List<(IRawElementProviderSimple Provider, int Result)>();
            observeDisconnect = (provider, hr) => disconnected.Add((provider, hr));

            void CheckStale()
            {
                ChromeUiVerification.Require(captionProvider == null && root.ProviderOptions == default &&
                    root.HostRawElementProvider == null && root.GetPropertyValue(NamePropertyId) == null &&
                    root.GetPatternProvider(InvokePatternId) == null && root.FragmentRoot == null && root.GetRuntimeId() == null &&
                    root.GetEmbeddedFragmentRoots() == null && root.GetFocus() == null &&
                    root.Navigate(NavigateDirection.FirstChild) == null && root.Navigate(NavigateDirection.LastChild) == null &&
                    root.ElementProviderFromPoint(point.X, point.Y) == null && root.BoundingRectangle.Equals(default(UiaRect)),
                    "已销毁的 UIA 根仍在提供窗口或子节点");
                foreach (var button in buttons)
                {
                    ChromeUiVerification.Require(button.ProviderOptions == default && button.HostRawElementProvider == null &&
                        button.BoundingRectangle.Equals(default(UiaRect)) && button.FragmentRoot == null &&
                        button.GetPropertyValue(IsOffscreenPropertyId) == null && button.GetPropertyValue(NamePropertyId) == null &&
                        button.GetPropertyValue(ControlTypePropertyId) == null && button.GetPropertyValue(IsEnabledPropertyId) == null &&
                        button.GetPatternProvider(InvokePatternId) == null && button.GetRuntimeId() == null &&
                        button.GetEmbeddedFragmentRoots() == null && button.Navigate(NavigateDirection.Parent) == null &&
                        button.Navigate(NavigateDirection.NextSibling) == null && button.Navigate(NavigateDirection.PreviousSibling) == null,
                        "已销毁的 UIA 按钮仍可访问");
                    button.Invoke();
                }
                ChromeUiVerification.Require(items.All(item => item.Bounds.IsEmpty), "销毁时无障碍按钮仍有屏幕坐标");
            }

            // Keep test failures inside managed code instead of throwing through WM_DESTROY.
            Exception? duringDestroy = new InvalidOperationException("未收到 HandleDestroyed");
            HandleDestroyed += (_, _) =>
            {
                try { CheckStale(); duringDestroy = null; }
                catch (Exception e) { duringDestroy = e; }
            };
            DestroyHandle();
            observeProviderCall = null; // The next calls deliberately use stale managed references directly on the MTA.
            observeDisconnect = null;
            if (duringDestroy != null) throw new InvalidOperationException("句柄销毁期间 UIA 守卫失效", duringDestroy);
            ChromeUiVerification.Require(!IsHandleCreated, "DestroyHandle 后 HWND 仍存在");
            ChromeUiVerification.Require(disconnected.Select(d => d.Provider).SequenceEqual(buttons.Cast<IRawElementProviderSimple>().Append(root)) &&
                disconnected.All(d => d.Result == 0), $"UIA 断开结果 {string.Join(", ", disconnected.Select(d => $"0x{d.Result:X8}"))}");
            return CheckStale;
        }
    }
}
