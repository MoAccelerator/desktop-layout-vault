using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>A reusable notification-area popup. Only ShowAt opens or activates a window.</summary>
internal sealed class TrayPopupMenu : ChromeForm
{
    private const int MenuWidth = 320, HeaderHeight = 68, PaddingY = 8, RowHeight = 36, DividerHeight = 12;
    private const int MenuHeight = HeaderHeight + 2 * PaddingY + 9 * RowHeight + 3 * DividerHeight;
    private const TextFormatFlags TextFlags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter
        | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
    private static readonly VaultCommand[] Commands = Enum.GetValues<VaultCommand>();
    private static string Caption(VaultCommand command) => command switch
    {
        VaultCommand.Open => "打开布局保险箱",
        VaultCommand.Guard => "打开窗口守护与防漂移",
        VaultCommand.Capture => "记录当前窗口位置与大小",
        VaultCommand.Restore => "立即归位漂移窗口",
        VaultCommand.Undo => "撤回上次窗口归位",
        VaultCommand.Rescue => "一键召回异常窗口",
        VaultCommand.Save => "保存当前桌面",
        VaultCommand.DefaultLayout => "恢复当前屏幕的默认布局",
        VaultCommand.Exit => "退出",
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    private readonly record struct MenuStatus(int Remembered, int Drifted, int Abnormal, string? Hotkey,
        bool CanUndo, bool Enabled, bool Quiet, HotkeyStatus HotkeyStatus, bool DisplayOffOrLocked);

    private MenuStatus status;
    private string rememberedText = "", driftText = "", abnormalText = "";
    private readonly System.Windows.Forms.Timer fallback = new() { Interval = 80 };
    private nint initialForeground;
    private Point? anchor, lastPointer;
    private VaultCommand? pressed;
    internal event Action<VaultCommand>? CommandInvoked;
    internal VaultCommand? Highlighted { get; private set; }
    internal bool CanUndo => status.CanUndo;
    private string? RegisteredShortcut => status.HotkeyStatus == HotkeyStatus.Registered ? status.Hotkey : null;
    internal string RescueShortcut { get; private set; } = "";
    internal Color ShortcutColor => status.HotkeyStatus switch
    {
        HotkeyStatus.Conflict => UiTheme.Danger,
        HotkeyStatus.Invalid or HotkeyStatus.Error => UiTheme.Amber,
        _ => UiTheme.TextMuted
    };
    internal string GuardState { get; private set; } = "";
    internal string StatusText => $"{GuardState} · {rememberedText} · {driftText} · {abnormalText}";
    internal bool FallbackRunning => fallback.Enabled;

    internal TrayPopupMenu() : base(showCaption: false)
    {
        Text = AccessibleName = "桌面布局保险箱";
        AccessibleRole = AccessibleRole.MenuPopup;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = UiTheme.Card;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        fallback.Tick += PollForeground;
        UpdateStatus(0, 0, 0, null, false);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    internal void UpdateStatus(int remembered, int drifted, int abnormal, string? hotkey, bool canUndo,
        bool enabled = true, bool quiet = false, HotkeyStatus hotkeyStatus = HotkeyStatus.Registered,
        bool displayOffOrLocked = false)
    {
        var next = new MenuStatus(remembered, drifted, abnormal, hotkey, canUndo, enabled, quiet, hotkeyStatus, displayOffOrLocked);
        if (status == next) return;
        bool shortcutChanged = status.Hotkey != hotkey || status.HotkeyStatus != hotkeyStatus;
        status = next;
        GuardState = displayOffOrLocked ? "息屏或锁屏中" : !enabled ? "守护已暂停" : quiet ? "游戏静默中" : "守护运行中";
        rememberedText = $"已记忆 {remembered} 窗";
        driftText = $"漂移 {drifted}";
        abnormalText = $"异常 {abnormal}";
        RescueShortcut = hotkeyStatus switch
        {
            HotkeyStatus.Conflict => $"冲突 · {hotkey}",
            HotkeyStatus.Error => $"注册失败 · {hotkey}",
            HotkeyStatus.Invalid => "快捷键无效",
            _ => string.IsNullOrWhiteSpace(hotkey) ? "未设快捷键" : hotkey
        };
        AccessibleDescription = $"{StatusText} · {RescueShortcut}";
        if (!canUndo && Highlighted == VaultCommand.Undo) SetHighlight(null);
        if (!canUndo && pressed == VaultCommand.Undo) pressed = null;
        if (shortcutChanged)
        {
            if (anchor is Point point) PositionAt(point);
            else ClientSize = PreferredMenuSize;
        }
        Invalidate();
    }

    // The anchor can lie outside the work area, including on a taskbar above or left of the origin.
    internal static Rectangle CalculateBounds(Point anchor, Size preferred, Rectangle workingArea, int gap = 6)
    {
        if (workingArea.Width <= 0 || workingArea.Height <= 0) return Rectangle.Empty;
        int width = Math.Clamp(preferred.Width, 1, workingArea.Width);
        int height = Math.Clamp(preferred.Height, 1, workingArea.Height);
        int Align(int pointer, int start, int span, int length)
        {
            int margin = Math.Clamp(gap, 0, (span - length) / 2);
            int position = pointer < start + span / 2 ? pointer + margin : pointer - margin - length;
            return Math.Clamp(position, start + margin, start + span - length - margin);
        }
        return new Rectangle(Align(anchor.X, workingArea.Left, workingArea.Width, width),
            Align(anchor.Y, workingArea.Top, workingArea.Height, height), width, height);
    }

    private static int TextWidth(string text, Font font) =>
        TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;

    // Measure the actual shortcut and any registration warning at the target monitor's DPI.
    private Size PreferredMenuSize => new(Math.Max(UiTheme.ScaleLogical(this, MenuWidth),
        UiTheme.ScaleLogical(this, 168) + TextWidth(RescueShortcut, UiTheme.For(this).Small) + UiTheme.ScaleLogical(this, 23)),
        UiTheme.ScaleLogical(this, MenuHeight));

    private void PositionAt(Point point)
    {
        Bounds = CalculateBounds(point, PreferredMenuSize, Screen.FromPoint(point).WorkingArea, UiTheme.ScaleLogical(this, 6));
    }

    internal void ShowAt(Point point)
    {
        if (IsDisposed || Disposing || !Enabled || (IsHandleCreated && !IsWindowEnabled(Handle))) return;
        fallback.Stop();
        ClearSelection();
        if (!IsOfflinePreview)
        {
            anchor = point;
            PositionAt(point);
            // Establish the target DPI before measuring a newly created or relocated menu.
            if (!IsHandleCreated) _ = Handle;
            Font = UiTheme.For(this).Body;
            PositionAt(point);
        }
        if (!Visible) Show();
        if (!Visible) return;
        if (!IsOfflinePreview)
        {
            SetForegroundWindow(Handle);
            Activate();
            PostMessageW(Handle, 0 /* WM_NULL */, 0, 0);
        }
        initialForeground = IsOfflinePreview ? 0 : GetForegroundWindow();
        if (Visible && initialForeground != Handle) fallback.Start();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        e.Cancel = true; // The suggested bounds can extend behind a taskbar. Recalculate from the anchor instead.
        base.OnDpiChanged(e);
        Font = UiTheme.For(this).Body;
        if (anchor is Point point) PositionAt(point);
        else ClientSize = PreferredMenuSize;
        Invalidate();
    }

    private void ClearSelection()
    {
        pressed = null;
        lastPointer = null;
        SetHighlight(null);
    }

    internal void Dismiss()
    {
        fallback.Stop();
        anchor = null;
        ClearSelection();
        if (Capture) Capture = false;
        if (!Visible) return;
        Hide();
        if (IsHandleCreated) PostMessageW(Handle, 0 /* WM_NULL */, 0, 0);
    }

    private void PollForeground(object? sender, EventArgs e)
    {
        if (!Visible || IsOfflinePreview) return;
        bool outsidePress = !Bounds.Contains(Cursor.Position) &&
            (GetAsyncKeyState(0x01) < 0 || GetAsyncKeyState(0x02) < 0 || GetAsyncKeyState(0x04) < 0);
        CheckFallback(GetForegroundWindow(), outsidePress);
    }

    internal void CheckFallback(nint foreground, bool outsidePress)
    {
        if (!Visible || !fallback.Enabled) return;
        // Foreground ownership may be granted asynchronously. OnDeactivate then takes over.
        if (outsidePress || (foreground != initialForeground && foreground != Handle)) Dismiss();
        else if (foreground == Handle) fallback.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible) fallback.Stop();
        base.OnVisibleChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) fallback.Dispose();
        base.Dispose(disposing);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x001F /* WM_CANCELMODE */ && Visible && !Disposing)
        {
            Dismiss();
            m.Result = 0;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!Disposing && Visible) Dismiss();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Dismiss();
        }
        base.OnFormClosing(e);
    }

    internal bool IsItemEnabled(VaultCommand command) =>
        (uint)command < Commands.Length && (command != VaultCommand.Undo || CanUndo);

    internal void SetHighlight(VaultCommand? command)
    {
        if (command.HasValue && !IsItemEnabled(command.Value)) command = null;
        if (Highlighted == command) return;
        Highlighted = command;
        if (Visible && command is VaultCommand item)
            AccessibilityNotifyClients(AccessibleEvents.Focus, (int)item);
        Invalidate();
    }

    private void InvokeItem(VaultCommand command)
    {
        if (!IsItemEnabled(command)) return;
        // Close first. The callback may open a modal dialog or dispose this menu during application exit.
        Dismiss();
        CommandInvoked?.Invoke(command);
    }

    internal bool HandleMenuKey(Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape:
            case Keys.Alt | Keys.F4:
                Dismiss();
                break;
            case Keys.Enter:
            case Keys.Space:
                if (Highlighted is VaultCommand item) InvokeItem(item);
                break;
            case Keys.Home:
            case Keys.End:
                SetHighlight(keyData == Keys.Home ? Commands[0] : Commands[^1]);
                break;
            case Keys.Up:
            case Keys.Down:
                int step = keyData == Keys.Up ? -1 : 1;
                int index = Highlighted is VaultCommand current ? (int)current : step > 0 ? -1 : 0;
                do { index = (index + step + Commands.Length) % Commands.Length; }
                while (!IsItemEnabled(Commands[index]));
                SetHighlight(Commands[index]);
                break;
            default:
                return false;
        }
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        HandleMenuKey(keyData) || base.ProcessCmdKey(ref msg, keyData);

    private VaultCommand? HitItem(Point location)
    {
        foreach (var command in Commands)
            if (IsItemEnabled(command) && GetItemBounds(command).Contains(location)) return command;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (lastPointer == e.Location) return;
        lastPointer = e.Location;
        SetHighlight(HitItem(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        lastPointer = null;
        SetHighlight(null);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        pressed = HitItem(e.Location);
        SetHighlight(pressed);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var released = pressed;
        pressed = null;
        Invalidate();
        if (released is VaultCommand command && HitItem(e.Location) == command) InvokeItem(command);
    }

    // Derive paint and hit geometry from the same client size. On short displays tighten the rows
    // first so the two lines in the header stay readable at high display scales.
    private int HeaderPixels => Math.Min(UiTheme.ScaleLogical(this, HeaderHeight), ClientSize.Height / 4);
    private int X(int logical) => Math.Min(UiTheme.ScaleLogical(this, logical), (int)Math.Round((double)logical * ClientSize.Width / MenuWidth));
    private int Y(int logical) => (int)Math.Round((double)logical * HeaderPixels / HeaderHeight);
    private int RowOffset(int logical) => (int)Math.Round((double)logical * (ClientSize.Height - HeaderPixels) / (MenuHeight - HeaderHeight));
    private int Scaled(int logical) => Math.Min(X(logical), Y(logical));

    internal Rectangle BadgeBounds
    {
        get
        {
            int right = ClientSize.Width - X(18);
            int width = X(20) + TextWidth(GuardState, UiTheme.For(this).SmallBold) + X(10);
            return Rectangle.FromLTRB(right - width, Y(12), right, Y(34));
        }
    }

    internal Rectangle BadgeTextBounds => BadgeTextArea(BadgeBounds);
    private Rectangle BadgeTextArea(Rectangle badge) =>
        Rectangle.FromLTRB(badge.Left + X(20), badge.Top, badge.Right - X(8), badge.Bottom);
    internal Rectangle TitleBounds => TitleArea(BadgeBounds);
    private Rectangle TitleArea(Rectangle badge) => Rectangle.FromLTRB(X(60), Y(10), badge.Left - X(6), Y(35));
    internal Rectangle ShortcutBounds => HintArea(GetItemBounds(VaultCommand.Rescue));
    private Rectangle HintArea(Rectangle row) => Rectangle.FromLTRB(X(168), row.Top, ClientSize.Width - X(23), row.Bottom);

    internal Rectangle GetItemBounds(VaultCommand command)
    {
        int group = command switch
        {
            VaultCommand.Open or VaultCommand.Guard => 0,
            VaultCommand.Save or VaultCommand.DefaultLayout => 2,
            VaultCommand.Exit => 3,
            _ => 1
        };
        int top = PaddingY + (int)command * RowHeight + group * DividerHeight;
        return Rectangle.FromLTRB(X(8), HeaderPixels + RowOffset(top), ClientSize.Width - X(8), HeaderPixels + RowOffset(top + RowHeight));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        DrawHeader(g);
        using var divider = new SolidBrush(UiTheme.Blend(BackColor, UiTheme.Border, 0.86F));
        void Rule(int y) => g.FillRectangle(divider, X(18), y, ClientSize.Width - X(36), Math.Max(1, Scaled(1)));
        Rule(HeaderPixels);
        foreach (var command in Commands)
        {
            Rectangle row = GetItemBounds(command);
            if (command is VaultCommand.Capture or VaultCommand.Save or VaultCommand.Exit)
                Rule(row.Top - RowOffset(DividerHeight / 2));
            DrawItem(g, command, row);
        }
        base.OnPaint(e);
    }

    private void DrawHeader(Graphics g)
    {
        var fonts = UiTheme.For(this);
        int icon = Scaled(32);
        if (icon > 0) g.DrawIcon(AppIcon.Shared, new Rectangle(X(34) - icon / 2, Y(34) - icon / 2, icon, icon));
        var badge = BadgeBounds;
        Color state = status.DisplayOffOrLocked ? UiTheme.Sky : !status.Enabled ? UiTheme.TextMuted :
            status.Quiet ? UiTheme.Violet : UiTheme.Accent;
        using (var path = UiTheme.RoundedRect(badge, badge.Height / 2F))
        using (var tint = new SolidBrush(UiTheme.Blend(BackColor, state, 0.10F)))
        using (var dot = new SolidBrush(state))
        {
            g.FillPath(tint, path);
            int d = Scaled(6);
            g.FillEllipse(dot, badge.Left + X(12) - d / 2, Y(23) - d / 2, d, d);
        }
        TextRenderer.DrawText(g, GuardState, fonts.SmallBold, BadgeTextArea(badge), state, TextFlags);
        TextRenderer.DrawText(g, Text, fonts.Subheading, TitleArea(badge), UiTheme.Text, TextFlags);

        int x = X(60);
        void DrawPart(string text, Color color)
        {
            if (x >= badge.Right) return;
            TextRenderer.DrawText(g, text, fonts.Small, Rectangle.FromLTRB(x, Y(35), badge.Right, Y(56)), color, TextFlags);
            x += TextWidth(text, fonts.Small);
        }
        DrawPart(rememberedText, UiTheme.TextMuted);
        DrawPart(" · ", UiTheme.TextMuted);
        DrawPart(driftText, status.Drifted > 0 ? UiTheme.Amber : UiTheme.TextMuted);
        DrawPart(" · ", UiTheme.TextMuted);
        DrawPart(abnormalText, status.Abnormal > 0 ? UiTheme.Danger : UiTheme.TextMuted);
    }

    private void DrawItem(Graphics g, VaultCommand command, Rectangle row)
    {
        bool enabled = IsItemEnabled(command), hot = Highlighted == command;
        bool primary = command == VaultCommand.Open;
        var fonts = UiTheme.For(this);
        Color accent = command == VaultCommand.Exit ? UiTheme.Danger : UiTheme.Accent;
        if (hot)
        {
            var body = Rectangle.Inflate(row, 0, -RowOffset(1));
            using var path = UiTheme.RoundedRect(body, body.Height / 2F);
            using var fill = new SolidBrush(UiTheme.Blend(BackColor, accent, pressed == command ? 0.23F : 0.14F));
            using var line = new Pen(UiTheme.Blend(BackColor, accent, 0.31F), Math.Max(1, Scaled(1)));
            g.FillPath(fill, path);
            g.DrawPath(line, path);
        }
        Color text = !enabled ? UiTheme.TextDim : primary || command == VaultCommand.Exit ? accent : UiTheme.Text;
        Color icon = !enabled ? UiTheme.TextDim : primary || hot || command is VaultCommand.Exit or VaultCommand.Rescue ? accent : UiTheme.TextMuted;
        int center = row.Top + row.Height / 2;
        UiTheme.DrawCommandIcon(g, command, X(30), center, Math.Min(Scaled(20), RowOffset(28)), icon);
        int right = ClientSize.Width - X(23);
        string hint = command switch
        {
            VaultCommand.Rescue => RescueShortcut,
            VaultCommand.Restore when status.Drifted > 0 => driftText,
            VaultCommand.Undo when !enabled => "暂无记录",
            _ => ""
        };
        if (hint.Length > 0)
        {
            Color color = !enabled ? UiTheme.TextDim : command == VaultCommand.Restore ? UiTheme.Amber : ShortcutColor;
            TextRenderer.DrawText(g, hint, fonts.Small, HintArea(row), color, TextFlags | TextFormatFlags.Right);
            right = X(161);
        }
        else if (command is VaultCommand.Open or VaultCommand.Guard)
        {
            using var arrow = new Pen(icon, Math.Max(1, Scaled(3) / 2F)) { LineJoin = LineJoin.Round };
            int r = Scaled(4);
            g.DrawLine(arrow, right - 2 * r, center + r, right, center - r);
            g.DrawLine(arrow, right - 2 * r, center - r, right, center - r);
            g.DrawLine(arrow, right, center - r, right, center + r);
            right -= X(18);
        }
        bool compact = row.Height < UiTheme.ScaleLogical(this, 21);
        var font = compact ? (primary ? fonts.SmallBold : fonts.Small) : (primary ? fonts.BodyBold : fonts.Body);
        TextRenderer.DrawText(g, Caption(command), font,
            Rectangle.FromLTRB(X(52), row.Top, right, row.Bottom), text, TextFlags);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new MenuAccessibility(this);

    private sealed class MenuAccessibility : ControlAccessibleObject
    {
        private readonly TrayPopupMenu menu;
        private readonly ItemAccessibility[] items;

        internal MenuAccessibility(TrayPopupMenu owner) : base(owner)
        {
            menu = owner;
            items = Array.ConvertAll(Commands, command => new ItemAccessibility(owner, command));
        }

        public override int GetChildCount() => items.Length;
        public override AccessibleObject? GetChild(int index) => (uint)index < items.Length ? items[index] : null;
        public override AccessibleObject? GetFocused() => menu.Highlighted is VaultCommand item ? items[(int)item] : null;
        public override AccessibleObject? HitTest(int x, int y)
        {
            foreach (var item in items)
                if (item.Bounds.Contains(x, y)) return item;
            return Bounds.Contains(x, y) ? this : null;
        }
    }

    private sealed class ItemAccessibility(TrayPopupMenu menu, VaultCommand command) : AccessibleObject
    {
        public override string? Name { get => Caption(command); set { } }
        public override AccessibleRole Role => AccessibleRole.MenuItem;
        public override AccessibleObject Parent => menu.AccessibilityObject;
        public override Rectangle Bounds => menu.Visible ? menu.RectangleToScreen(menu.GetItemBounds(command)) : Rectangle.Empty;
        public override AccessibleStates State =>
            !menu.Visible ? AccessibleStates.Invisible :
            !menu.IsItemEnabled(command) ? AccessibleStates.Unavailable :
            menu.Highlighted == command ? AccessibleStates.Focusable | AccessibleStates.Focused : AccessibleStates.Focusable;
        public override string? Description => command == VaultCommand.Rescue ? menu.RescueShortcut : null;
        public override string? KeyboardShortcut =>
            command == VaultCommand.Rescue ? menu.RegisteredShortcut : null;
        public override string DefaultAction => "执行";
        public override void DoDefaultAction()
        {
            if (menu.Visible) menu.InvokeItem(command);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int virtualKey);
}
