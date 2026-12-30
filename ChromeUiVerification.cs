using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>Offline only. Real HWNDs are transparent, off-screen and never activated.</summary>
internal static class ChromeUiVerification
{
    public static void Run(Action<string, Action> test)
    {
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
                return (int)SendMessage(form.Handle, 0x84, 0, (point.Y << 16) | (point.X & 0xFFFF));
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
                Rectangle work = Screen.FromHandle(form.Handle).WorkingArea;
                Require(work == area && work == form.Bounds, $"实际最大化偏差 {form.Left - work.Left},{form.Top - work.Top} 尺寸差 {form.Width - work.Width},{form.Height - work.Height}");
                Require(NativeHit(1, mid) == ChromeForm.HTCAPTION, "最大化后仍可拖动左侧调整尺寸");
                SendMessage(form.Handle, 0xA3, ChromeForm.HTCAPTION, 0);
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

        test("chrome-png-alpha-matches-region", () =>
        {
            using var menu = new TrayPopupMenu();
            menu.PrepareOfflinePreview();
            string file = Path.Combine(Path.GetTempPath(), $"dlv-outline-{Guid.NewGuid():N}.png");
            try
            {
                menu.SavePreviewPng(file);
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
            test($"chrome-tray-dialog-scale-{scale * 100}", () => AtScale(scale, () =>
            {
                using var menu = new TrayPopupMenu();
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
                Verify(new CollectionDialog.OperationWindow("撤回上次收纳", "正在核对原路径、移回文件并恢复图标位置…",
                    new LayoutStore(), () => new CollectionResult(0, 0, 0, 0, "", "", null, "")));
                var time = DateTimeOffset.UnixEpoch;
                Verify(new CollectionDialog.UndoConfirmDialog(new UndoSummary("example", "双屏工作区", time, "示例文件夹", "示例清单", 3, 7)));
                Verify(new CollectionDialog.ResumeConfirmDialog(new PendingCollectionOperation("example", "双屏工作区",
                    "rolling-back", time, "示例文件夹", "示例清单", 3, null)));
            }));

            test($"chrome-layout-and-four-guard-pages-{scale * 100}", () => AtScale(scale, () =>
            {
                using var form = new MainForm(isRenderPreview: true);
                form.Show();
                Require(form.CaptionHeight == form.Padding.Top && form.CaptionHeight == UiTheme.ScaleLogical(form, 49),
                    "主窗标题未缩放");
                CheckLayout(form);
                if (scale == 1F)
                {
                    var normal = form.Size;
                    form.Size = form.MinimumSize;
                    CheckLayout(form);
                    form.Size = normal;
                }
                form.SelectWorkspaceTab(1);
                var panel = Descendants(form).OfType<WindowRescuePanel>().Single();
                for (int i = 0; i < 4; i++)
                {
                    panel.SelectSubTab(i);
                    Require(panel.ActiveSubTabIndex == i, "守护页未切换");
                    CheckLayout(form);
                }
            }));
        }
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

    private static uint GdiCount() => GetGuiResources(GetCurrentProcess(), 0);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(nint process, uint flag);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
