using System.Drawing.Drawing2D;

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

    private (int Remembered, int Drifted, int Abnormal, string Shortcut, bool CanUndo, bool Enabled, bool Quiet) status;
    private string guardState = "", summary = "", driftHint = "";
    private Point? anchor, lastPointer;
    private VaultCommand? pressed;
    internal event Action<VaultCommand>? CommandInvoked;
    internal VaultCommand? Highlighted { get; private set; }
    internal bool CanUndo => status.CanUndo;
    internal string RescueShortcut => status.Shortcut;
    internal string StatusText => $"{guardState} · {summary}";

    internal TrayPopupMenu() : base(showCaption: false)
    {
        Text = AccessibleName = "桌面布局保险箱";
        AccessibleRole = AccessibleRole.MenuPopup;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = UiTheme.Card;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        ClientSize = PreferredMenuSize;
        UpdateStatus(0, 0, 0, null, false);
    }

    internal void UpdateStatus(int remembered, int drifted, int abnormal, string? hotkey, bool canUndo,
        bool enabled = true, bool quiet = false)
    {
        string shortcut = string.IsNullOrWhiteSpace(hotkey) ? "未设快捷键" : hotkey;
        var next = (remembered, drifted, abnormal, shortcut, canUndo, enabled, quiet);
        if (status == next) return;
        int previousWidth = LogicalMenuWidth;
        status = next;
        guardState = !enabled ? "守护已暂停" : quiet ? "游戏静默中" : "守护运行中";
        summary = $"已记忆 {remembered} 窗 · 漂移 {drifted} · 异常 {abnormal}";
        driftHint = drifted > 0 ? $"漂移 {drifted}" : "";
        AccessibleDescription = StatusText;
        if (!canUndo && Highlighted == VaultCommand.Undo) SetHighlight(null);
        if (!canUndo && pressed == VaultCommand.Undo) pressed = null;
        if (previousWidth != LogicalMenuWidth)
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

    // Keep the label column fixed and leave space for combinations such as Ctrl+Alt+Shift+Win+PrintScreen.
    private int LogicalMenuWidth => MenuWidth + Math.Clamp((status.Shortcut?.Length ?? 0) - 18, 0, 12) * 6;
    private Size PreferredMenuSize => new(UiTheme.ScaleLogical(this, LogicalMenuWidth), UiTheme.ScaleLogical(this, MenuHeight));

    private void PositionAt(Point point)
    {
        Bounds = CalculateBounds(point, PreferredMenuSize, Screen.FromPoint(point).WorkingArea, UiTheme.ScaleLogical(this, 6));
    }

    internal void ShowAt(Point point)
    {
        if (IsDisposed || Disposing) return;
        ClearSelection();
        anchor = point;
        PositionAt(point);
        // Create the HWND on the target monitor before measuring against its actual per-monitor DPI.
        if (!IsHandleCreated) _ = Handle;
        PositionAt(point);
        if (!Visible) Show();
        if (!ContainsFocus) Activate();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        e.Cancel = true; // The suggested bounds can extend behind a taskbar. Recalculate from the anchor instead.
        if (anchor is Point point) PositionAt(point);
        else ClientSize = PreferredMenuSize;
    }

    private void ClearSelection()
    {
        pressed = null;
        lastPointer = null;
        SetHighlight(null);
    }

    private void Dismiss()
    {
        anchor = null;
        ClearSelection();
        if (Visible) Hide();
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
    private int X(int logical) => (int)Math.Round((double)logical * ClientSize.Width / LogicalMenuWidth);
    private int Y(int logical) => (int)Math.Round((double)logical * HeaderPixels / HeaderHeight);
    private int RowOffset(int logical) => (int)Math.Round((double)logical * (ClientSize.Height - HeaderPixels) / (MenuHeight - HeaderHeight));
    private int Scaled(int logical) => Math.Min(X(logical), Y(logical));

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
        int icon = Scaled(32);
        if (icon > 0) g.DrawIcon(AppIcon.Shared, new Rectangle(X(34) - icon / 2, Y(34) - icon / 2, icon, icon));
        int right = ClientSize.Width - X(18);
        var badge = Rectangle.FromLTRB(right - X(90), Y(12), right, Y(34));
        Color state = !status.Enabled ? UiTheme.TextMuted : status.Quiet ? UiTheme.Violet : UiTheme.Accent;
        using (var path = UiTheme.RoundedRect(badge, badge.Height / 2F))
        using (var tint = new SolidBrush(UiTheme.Blend(BackColor, state, 0.10F)))
        using (var dot = new SolidBrush(state))
        {
            g.FillPath(tint, path);
            int d = Scaled(6);
            g.FillEllipse(dot, badge.Left + X(12) - d / 2, Y(23) - d / 2, d, d);
        }
        TextRenderer.DrawText(g, guardState, UiTheme.SmallBold,
            Rectangle.FromLTRB(badge.Left + X(20), badge.Top, badge.Right - X(6), badge.Bottom), state, TextFlags);
        TextRenderer.DrawText(g, Text, UiTheme.Subheading, Rectangle.FromLTRB(X(60), Y(10), badge.Left - X(6), Y(35)),
            UiTheme.Text, TextFlags);
        TextRenderer.DrawText(g, summary, UiTheme.Small, Rectangle.FromLTRB(X(60), Y(35), right, Y(56)),
            status.Drifted > 0 || status.Abnormal > 0 ? UiTheme.Amber : UiTheme.TextMuted, TextFlags);
    }

    private void DrawItem(Graphics g, VaultCommand command, Rectangle row)
    {
        bool enabled = IsItemEnabled(command), hot = Highlighted == command;
        bool primary = command is VaultCommand.Open or VaultCommand.Rescue;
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
        Color icon = !enabled ? UiTheme.TextDim : primary || hot || command == VaultCommand.Exit ? accent : UiTheme.TextMuted;
        int center = row.Top + row.Height / 2;
        UiTheme.DrawCommandIcon(g, command, X(30), center, Math.Min(Scaled(20), RowOffset(28)), icon);
        int right = ClientSize.Width - X(23);
        string hint = command switch
        {
            VaultCommand.Rescue => RescueShortcut,
            VaultCommand.Restore => driftHint,
            VaultCommand.Undo when !enabled => "暂无记录",
            _ => ""
        };
        if (hint.Length > 0)
        {
            Color color = !enabled ? UiTheme.TextDim : command == VaultCommand.Restore ? UiTheme.Amber : UiTheme.TextMuted;
            TextRenderer.DrawText(g, hint, UiTheme.Small, Rectangle.FromLTRB(X(168), row.Top, right, row.Bottom),
                color, TextFlags | TextFormatFlags.Right);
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
        var font = compact ? (primary ? UiTheme.SmallBold : UiTheme.Small) : (primary ? UiTheme.BodyBold : UiTheme.Body);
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
        public override string? KeyboardShortcut =>
            command == VaultCommand.Rescue && menu.RescueShortcut != "未设快捷键" ? menu.RescueShortcut : null;
        public override string DefaultAction => "执行";
        public override void DoDefaultAction()
        {
            if (menu.Visible) menu.InvokeItem(command);
        }
    }
}
