using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>
/// Shared dark "cyber stage" palette, cached fonts and native dark chrome helpers.
/// Every window uses these cached fonts, so dialogs never allocate their own GDI font handles.
/// </summary>
internal static class UiTheme
{
    public static readonly Color Background = Color.FromArgb(13, 17, 23);
    public static readonly Color Canvas = Color.FromArgb(9, 13, 19);
    public static readonly Color Card = Color.FromArgb(21, 28, 37);
    public static readonly Color Surface = Color.FromArgb(30, 40, 53);
    public static readonly Color SurfaceHover = Color.FromArgb(42, 57, 73);
    public static readonly Color Border = Color.FromArgb(48, 63, 78);
    public static readonly Color Accent = Color.FromArgb(69, 225, 203);
    public static readonly Color AccentHover = Color.FromArgb(127, 240, 220);
    public static readonly Color AccentPress = Color.FromArgb(41, 190, 169);
    public static readonly Color Violet = Color.FromArgb(182, 158, 253);
    public static readonly Color Amber = Color.FromArgb(255, 195, 104);
    public static readonly Color Danger = Color.FromArgb(255, 127, 140);
    public static readonly Color Sky = Color.FromArgb(104, 199, 251);
    public static readonly Color Text = Color.FromArgb(235, 243, 249);
    public static readonly Color TextMuted = Color.FromArgb(175, 190, 207);
    public static readonly Color TextDim = Color.FromArgb(137, 157, 178);

    private const string Family = "Microsoft YaHei UI";
    internal static readonly int SystemDpi = GetDpiForSystem();
    private static readonly Dictionary<int, FontSet> Fonts = new();
    private static readonly Dictionary<Font, FontRole> Roles = new(ReferenceEqualityComparer.Instance);
    private static readonly ConditionalWeakTable<Control, FontRole> ControlRoles = new();
    private static readonly ConditionalWeakTable<ListView, StrongBox<bool>> FittingListViews = new();

    /// <summary>Preview-only render scale (always 1.0F during real runtime so PerMonitorV2 is unaffected).</summary>
    internal static float PreviewScale { get; private set; } = 1.0F;

    static UiTheme()
    {
        Application.ApplicationExit += (_, _) => ReleaseResources();
    }

    internal static void SetPreviewScaleForRender(float scale)
    {
        float clamped = Math.Clamp(scale, 1.0F, 2.5F);
        if (Math.Abs(clamped - PreviewScale) < 0.01F) return;
        PreviewScale = clamped;
        ReleaseResources();
    }

    internal static int ScaleLogical(Control control, int logicalPx) =>
        (int)Math.Round(control.LogicalToDeviceUnits(logicalPx) * PreviewScale);

    // GDI converts points to pixels at the system DPI. Only the monitor/system ratio is additional.
    internal sealed record FontRole(float Points, FontStyle Style = FontStyle.Regular, string Face = Family);
    internal sealed class FontSet(int dpi)
    {
        private static readonly FontRole DisplayRole = new(19, FontStyle.Bold), HeadingRole = new(13.5F, FontStyle.Bold),
            SubheadingRole = new(10.5F, FontStyle.Bold), BodyRole = new(9.5F), BoldRole = new(9.5F, FontStyle.Bold),
            SmallRole = new(8.5F), SmallBoldRole = new(8.5F, FontStyle.Bold), MonoRole = new(9, Face: "Consolas"),
            GlyphRole = new(15, FontStyle.Bold, "Segoe UI");
        private readonly Dictionary<FontRole, Font> cache = new();
        internal Font Get(FontRole role)
        {
            lock (Fonts)
            {
                if (!cache.TryGetValue(role, out var font))
                {
                    font = new Font(role.Face, role.Points * PreviewScale * dpi / SystemDpi, role.Style);
                    cache.Add(role, font);
                    Roles.Add(font, role);
                }
                return font;
            }
        }
        public Font Display => Get(DisplayRole);
        public Font Heading => Get(HeadingRole);
        public Font Subheading => Get(SubheadingRole);
        public Font Body => Get(BodyRole);
        public Font BodyBold => Get(BoldRole);
        public Font Small => Get(SmallRole);
        public Font SmallBold => Get(SmallBoldRole);
        public Font Mono => Get(MonoRole);
        public Font Glyph => Get(GlyphRole);
    }

    internal static FontSet For(Control control) => ForDpi(control.DeviceDpi);
    internal static FontSet ForDpi(int dpi)
    {
        lock (Fonts)
        {
            if (!Fonts.TryGetValue(dpi, out var set)) Fonts.Add(dpi, set = new FontSet(dpi));
            return set;
        }
    }

    public static Font Heading => ForDpi(SystemDpi).Heading;
    public static Font Subheading => ForDpi(SystemDpi).Subheading;
    public static Font Body => ForDpi(SystemDpi).Body;
    public static Font BodyBold => ForDpi(SystemDpi).BodyBold;
    public static Font Small => ForDpi(SystemDpi).Small;
    public static Font SmallBold => ForDpi(SystemDpi).SmallBold;
    public static Font Mono => ForDpi(SystemDpi).Mono;

    // WinForms may replace a control's font with a scaled copy on WM_DPICHANGED.
    // Remember its original role so every move starts at the same design size.
    internal static void ApplyFonts(Control root, int dpi)
    {
        var set = ForDpi(dpi);
        void Apply(Control control)
        {
            FontRole? role;
            lock (Fonts)
            {
                if (Roles.TryGetValue(control.Font, out role)) ControlRoles.AddOrUpdate(control, role);
                else ControlRoles.TryGetValue(control, out role);
            }
            if (role != null)
            {
                var target = set.Get(role);
                if (!ReferenceEquals(control.Font, target)) control.Font = target;
            }
            foreach (Control child in control.Controls) Apply(child);
        }
        root.SuspendLayout();
        try { Apply(root); }
        finally { root.ResumeLayout(true); }
    }

    /// <summary>Releases cached GDI fonts once the message loop has ended.</summary>
    public static void ReleaseResources()
    {
        lock (Fonts)
        {
            foreach (var font in Roles.Keys) font.Dispose();
            Roles.Clear();
            ControlRoles.Clear();
            Fonts.Clear();
        }
    }

    public static Color Blend(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0F, 1F);
        return Color.FromArgb(
            (int)Math.Round(from.A + (to.A - from.A) * amount),
            (int)Math.Round(from.R + (to.R - from.R) * amount),
            (int)Math.Round(from.G + (to.G - from.G) * amount),
            (int)Math.Round(from.B + (to.B - from.B) * amount));
    }

    public static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float diameter = Math.Max(0F, Math.Min(radius * 2F, Math.Min(bounds.Width, bounds.Height)));
        if (diameter < 1F)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    internal static void DrawCommandIcon(Graphics g, VaultCommand command, int x, int y, float size, Color color)
    {
        if (size < 1) return;
        var state = g.Save();
        g.TranslateTransform(x - size / 2F, y - size / 2F);
        g.ScaleTransform(size / 20F, size / 20F);
        using var pen = new Pen(color, 1.6F) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        void Line(int x1, int y1, int x2, int y2) => g.DrawLine(pen, x1, y1, x2, y2);
        void Box(int left, int top, int w, int h)
        {
            using var path = UiTheme.RoundedRect(new Rectangle(left, top, w, h), 1.8F);
            g.DrawPath(pen, path);
        }
        switch (command)
        {
            case VaultCommand.Open:
                Box(2, 3, 16, 11);
                Line(10, 14, 10, 17); Line(6, 17, 14, 17);
                break;
            case VaultCommand.Guard:
                using (var shield = new GraphicsPath())
                {
                    shield.AddLines(new Point[] { new(3, 5), new(10, 2), new(17, 5) });
                    shield.AddBezier(17, 5, 17, 12, 16, 15, 10, 18);
                    shield.AddBezier(10, 18, 4, 15, 3, 12, 3, 5);
                    g.DrawPath(pen, shield);
                }
                Line(7, 10, 9, 12); Line(9, 12, 13, 8);
                break;
            case VaultCommand.Capture:
                Line(2, 7, 2, 3); Line(2, 3, 6, 3); Line(14, 3, 18, 3); Line(18, 3, 18, 7);
                Line(2, 13, 2, 17); Line(2, 17, 6, 17); Line(14, 17, 18, 17); Line(18, 17, 18, 13);
                Box(6, 7, 8, 6);
                break;
            case VaultCommand.Restore:
                g.DrawEllipse(pen, 4, 4, 12, 12);
                Line(10, 2, 10, 6); Line(10, 14, 10, 18); Line(2, 10, 6, 10); Line(14, 10, 18, 10);
                break;
            case VaultCommand.Undo:
                Line(3, 8, 7, 4); Line(3, 8, 7, 12); Line(3, 8, 13, 8);
                g.DrawArc(pen, 9, 8, 8, 8, -90, 180); Line(13, 16, 9, 16);
                break;
            case VaultCommand.Rescue:
                g.DrawEllipse(pen, 2, 2, 16, 16);
                g.DrawEllipse(pen, 6, 6, 8, 8);
                Line(4, 4, 7, 7); Line(13, 13, 16, 16); Line(4, 16, 7, 13); Line(13, 7, 16, 4);
                break;
            case VaultCommand.Save:
                Box(3, 3, 14, 14); Box(6, 11, 8, 6);
                Line(7, 3, 7, 7); Line(7, 7, 13, 7); Line(13, 7, 13, 3);
                break;
            case VaultCommand.DefaultLayout:
                Box(2, 3, 16, 14); Line(9, 3, 9, 17); Line(9, 10, 18, 10);
                break;
            case VaultCommand.Exit:
                g.DrawArc(pen, 3, 3, 14, 14, -50, 280);
                Line(10, 2, 10, 10);
                break;
        }
        g.Restore(state);
    }

    public static void StyleForm(Form form)
    {
        form.BackColor = Background;
        form.ForeColor = Text;
        form.Font = Body;
        form.HandleCreated += (_, _) => ApplyDarkTitleBar(form.Handle);
        if (form.IsHandleCreated) ApplyDarkTitleBar(form.Handle);
    }

    /// <summary>Native dark caption (DWMWA_USE_IMMERSIVE_DARK_MODE 20, with the pre-20H1 value 19 as fallback).</summary>
    public static void ApplyDarkTitleBar(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        try
        {
            int enabled = 1;
            if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
            if (Environment.OSVersion.Version.Build < 22000)
            {
                int disabled = 1; // No system frame or glass margins behind the client-drawn border.
                DwmSetWindowAttribute(handle, 2 /* DWMWA_NCRENDERING_POLICY */, ref disabled, sizeof(int));
            }
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    internal static void SetNativeCorners(nint handle, bool maximized)
    {
        try
        {
            int preference = maximized ? 1 : 2; // DWMWCP_DONOTROUND / DWMWCP_ROUND
            int border = ColorTranslator.ToWin32(Border);
            DwmSetWindowAttribute(handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref preference, sizeof(int));
            DwmSetWindowAttribute(handle, 34 /* DWMWA_BORDER_COLOR */, ref border, sizeof(int));
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public static void SetNativeTheme(IntPtr handle, string theme)
    {
        if (handle == IntPtr.Zero) return;
        try { SetWindowTheme(handle, theme, null); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>Shows the vertical scrollbar of a read-only multi-line box only when its wrapped text overflows.</summary>
    public static void AutoScrollBars(TextBox box)
    {
        void Fit()
        {
            if (box.IsDisposed || !box.Multiline) return;
            int width = Math.Max(1, box.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
            var size = TextRenderer.MeasureText(box.Text + " ", box.Font, new Size(width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
            var wanted = box.ClientSize.Height > 0 && size.Height > box.ClientSize.Height ? ScrollBars.Vertical : ScrollBars.None;
            if (box.ScrollBars != wanted) box.ScrollBars = wanted;
        }
        box.TextChanged += (_, _) => Fit();
        box.FontChanged += (_, _) => Fit();
        box.Resize += (_, _) => Fit();
    }

    public static void UseDarkScrollbars(Control control)
    {
        void Apply()
        {
            try { SetWindowTheme(control.Handle, "DarkMode_Explorer", null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
        control.HandleCreated += (_, _) => Apply();
        if (control.IsHandleCreated) Apply();
    }

    public static Label MakeLabel(string text, Font font, Color color, bool autoSize = true) => new()
    {
        Text = text,
        Font = font,
        ForeColor = color,
        BackColor = Color.Transparent,
        AutoSize = autoSize,
        Margin = Padding.Empty,
        UseMnemonic = false
    };

    public static ListView CreateListView(params (string Title, int Width)[] columns)
    {
        var view = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            BorderStyle = BorderStyle.None,
            BackColor = Card,
            ForeColor = Text,
            Font = Body,
            OwnerDraw = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Dock = DockStyle.Fill,
            Margin = Padding.Empty
        };
        foreach (var column in columns) view.Columns.Add(column.Title, column.Width);
        view.DrawColumnHeader += (_, e) =>
        {
            using (var fill = new SolidBrush(Surface)) e.Graphics.FillRectangle(fill, e.Bounds);
            var textBounds = Rectangle.Inflate(e.Bounds, -8, 0);
            TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? "", For(view).SmallBold, textBounds, TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            using var line = new Pen(Border);
            e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        };
        view.DrawItem += (_, e) => e.DrawDefault = false;
        view.DrawSubItem += (_, e) =>
        {
            if (e.Item is null) return;
            var bounds = e.Bounds;
            if (e.ColumnIndex == 0 && view.Columns.Count > 0)
                bounds = new Rectangle(bounds.X, bounds.Y, view.Columns[0].Width, bounds.Height);
            Color background = e.Item.Selected ? Blend(Card, Accent, 0.22F)
                : e.ItemIndex % 2 == 0 ? Card : Blend(Card, Surface, 0.45F);
            using (var fill = new SolidBrush(background)) e.Graphics.FillRectangle(fill, bounds);
            var textBounds = Rectangle.Inflate(bounds, -8, 0);
            TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? "", For(view).Body, textBounds,
                e.ColumnIndex == 0 ? Text : TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        };
        view.HandleCreated += (_, _) =>
        {
            try
            {
                SetWindowTheme(view.Handle, "DarkMode_Explorer", null);
                IntPtr header = SendMessage(view.Handle, 0x101F /* LVM_GETHEADER */, IntPtr.Zero, IntPtr.Zero);
                if (header != IntPtr.Zero) SetWindowTheme(header, "DarkMode_ItemsView", null);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        };
        view.Resize += (_, _) => FitLastColumn(view);
        view.VisibleChanged += (_, _) => { if (view.Visible) FitLastColumn(view); };
        return view;
    }

    public static void FitLastColumn(ListView view)
    {
        if (view.IsDisposed || !view.IsHandleCreated || !view.Visible || view.Columns.Count == 0 || view.ClientSize.Width <= 0)
            return;
        StrongBox<bool> guard = FittingListViews.GetOrCreateValue(view);
        if (guard.Value) return;
        guard.Value = true;
        try
        {
            int others = 0;
            for (int index = 0; index < view.Columns.Count - 1; index++) others += view.Columns[index].Width;
            int width = Math.Max(120, view.ClientSize.Width - others - 2);
            int current = view.Columns[^1].Width;
            if (Math.Abs(current - width) > 2 || (others + current > view.ClientSize.Width && current != width))
                view.Columns[^1].Width = width;
        }
        finally { guard.Value = false; }
    }

    /// <summary>Rounded, dark single-line input dialog. Returns the trimmed text, or null when cancelled.</summary>
    public static string? PromptText(IWin32Window? owner, string title, string label, string value, int maxLength = 120)
    {
        using var dialog = new PromptForm(title, label, value, maxLength, standalone: owner is null);
        var result = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
        string text = dialog.Value.Trim();
        return result == DialogResult.OK && text.Length > 0 ? text : null;
    }

    internal sealed class PromptForm : ChromeForm
    {
        private readonly TextBox input;
        public string Value => input.Text;

        public PromptForm(string title, string label, string value, int maxLength, bool standalone)
        {
            SuspendLayout();
            Text = title;
            StartPosition = standalone ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
            ShowInTaskbar = standalone;
            TopMost = standalone;
            ClientSize = new Size(470, 220);

            // Qualified names: inside a Form, "Text" would otherwise bind to Form.Text.
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = UiTheme.Background, Padding = new Padding(22, 18, 22, 16) };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.Controls.Add(MakeLabel(label, UiTheme.Subheading, UiTheme.Text), 0, 0);

            var frame = new RoundedPanel { Dock = DockStyle.Fill, BackColor = UiTheme.Surface, Padding = new Padding(12, 9, 12, 7), Margin = new Padding(0, 10, 0, 0), Radius = 9 };
            input = new TextBox
            {
                Text = value, MaxLength = maxLength, BorderStyle = BorderStyle.None, BackColor = UiTheme.Surface,
                ForeColor = UiTheme.Text, Font = UiTheme.Body, Dock = DockStyle.Fill
            };
            input.Enter += (_, _) => frame.BorderColor = UiTheme.Accent;
            input.Leave += (_, _) => frame.BorderColor = UiTheme.Border;
            frame.Controls.Add(input);
            root.Controls.Add(frame, 0, 1);

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, BackColor = UiTheme.Background, Padding = new Padding(0, 14, 0, 0) };
            var ok = new VaultButton("保存", ButtonKind.Primary) { DialogResult = DialogResult.OK, Margin = Padding.Empty };
            var cancel = new VaultButton("取消") { DialogResult = DialogResult.Cancel, Margin = new Padding(0, 0, 10, 0) };
            actions.Controls.AddRange([ok, cancel]);
            root.Controls.Add(actions, 0, 2);
            Controls.Add(root);
            AcceptButton = ok;
            CancelButton = cancel;
            Shown += (_, _) => { if (!IsOfflinePreview) { input.Focus(); input.SelectAll(); } };
            ResumeLayout(false);
            PerformLayout();
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetDpiForSystem();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}

internal enum VaultCommand { Open, Guard, Capture, Restore, Undo, Rescue, Save, DefaultLayout, Exit }

internal enum ButtonKind { Primary, Secondary, Subtle, Danger, Warning }

/// <summary>Owner-drawn rounded button with eased hover/press feedback; keeps Button semantics (DialogResult, keyboard, accessibility).</summary>
internal sealed class VaultButton : Button
{
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 15 };
    private readonly VaultCommand? icon;
    private ButtonKind kind;
    private float hover;
    private bool pointerInside;
    private bool pressed;

    public VaultButton(string text, ButtonKind kind = ButtonKind.Secondary, VaultCommand? icon = null)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        this.kind = kind;
        this.icon = icon;
        Text = text;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseVisualStyleBackColor = false;
        Font = kind is ButtonKind.Primary or ButtonKind.Warning ? UiTheme.BodyBold : UiTheme.Body;
        Cursor = Cursors.Hand;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(76, 34);
        Padding = new Padding(11, 5, 11, 5);
        Margin = new Padding(0, 0, 8, 0);
        animation.Tick += (_, _) =>
        {
            float target = pointerInside && Enabled ? 1F : 0F;
            hover += (target - hover) * 0.32F;
            if (Math.Abs(target - hover) < 0.02F) { hover = target; animation.Stop(); }
            Invalidate();
        };
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ButtonKind Kind
    {
        get => kind;
        set { kind = value; Font = value is ButtonKind.Primary or ButtonKind.Warning ? UiTheme.For(this).BodyBold : UiTheme.For(this).Body; Invalidate(); }
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine);
        int width = text.Width + Padding.Horizontal + UiTheme.ScaleLogical(this, icon.HasValue ? 27 : 4);
        int height = text.Height + Padding.Vertical + UiTheme.ScaleLogical(this, 6);
        return new Size(Math.Max(width, MinimumSize.Width), Math.Max(height, MinimumSize.Height));
    }

    protected override void OnMouseEnter(EventArgs e) { pointerInside = true; animation.Start(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { pointerInside = false; pressed = false; animation.Start(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs mevent) { if (mevent.Button == MouseButtons.Left) pressed = true; Invalidate(); base.OnMouseDown(mevent); }
    protected override void OnMouseUp(MouseEventArgs mevent) { pressed = false; Invalidate(); base.OnMouseUp(mevent); }
    protected override void OnEnabledChanged(EventArgs e) { if (!Enabled) { hover = 0; pressed = false; } Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var graphics = pevent.Graphics;
        Color parent = Parent?.BackColor ?? UiTheme.Background;
        if (parent.A < 255) parent = UiTheme.Background;
        graphics.Clear(parent);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var (fill, border, text) = ResolveColors(parent);
        var bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
        if (pressed) bounds = RectangleF.Inflate(bounds, -1, -1);
        float radius = UiTheme.ScaleLogical(this, 8);
        using (var path = UiTheme.RoundedRect(bounds, radius))
        {
            if (fill.A > 0) { using var brush = new SolidBrush(fill); graphics.FillPath(brush, path); }
            if (border.A > 0) { using var pen = new Pen(border, 1F); graphics.DrawPath(pen, path); }
        }
        if (Focused && ShowFocusCues && Enabled)
        {
            var ring = RectangleF.Inflate(bounds, -2.5F, -2.5F);
            using var path = UiTheme.RoundedRect(ring, Math.Max(2F, radius - 2F));
            using var pen = new Pen(Color.FromArgb(170, kind is ButtonKind.Primary or ButtonKind.Warning ? UiTheme.Background : UiTheme.Accent), 1.2F) { DashStyle = DashStyle.Dot };
            graphics.DrawPath(pen, path);
        }
        var label = ClientRectangle;
        if (icon.HasValue)
        {
            int offset = UiTheme.ScaleLogical(this, 23);
            int side = UiTheme.ScaleLogical(this, 17);
            int labelWidth = TextRenderer.MeasureText(Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            int x = (Width - offset - labelWidth + side) / 2;
            UiTheme.DrawCommandIcon(graphics, icon.Value, x, Height / 2, side, text);
            label.X += offset;
            label.Width -= offset;
        }
        TextRenderer.DrawText(graphics, Text, Font, label, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    private (Color Fill, Color Border, Color Text) ResolveColors(Color parent)
    {
        if (!Enabled)
        {
            return kind switch
            {
                ButtonKind.Primary or ButtonKind.Warning => (UiTheme.Blend(UiTheme.Surface, kind == ButtonKind.Primary ? UiTheme.Accent : UiTheme.Amber, 0.22F), Color.Empty, UiTheme.TextDim),
                ButtonKind.Subtle => (Color.Empty, Color.Empty, UiTheme.TextDim),
                _ => (UiTheme.Blend(parent, UiTheme.Surface, 0.5F), UiTheme.Border, UiTheme.TextDim)
            };
        }
        float h = hover;
        switch (kind)
        {
            case ButtonKind.Primary:
                return (pressed ? UiTheme.AccentPress : UiTheme.Blend(UiTheme.Accent, UiTheme.AccentHover, h), Color.Empty, UiTheme.Background);
            case ButtonKind.Warning:
                var amberHover = UiTheme.Blend(UiTheme.Amber, Color.White, 0.25F);
                return (pressed ? UiTheme.Blend(UiTheme.Amber, Color.Black, 0.15F) : UiTheme.Blend(UiTheme.Amber, amberHover, h), Color.Empty, UiTheme.Background);
            case ButtonKind.Subtle:
                var subtleFill = pressed ? UiTheme.Blend(parent, UiTheme.Surface, 0.9F) : UiTheme.Blend(parent, UiTheme.Surface, h);
                return (h > 0.01F || pressed ? subtleFill : Color.Empty, Color.Empty, UiTheme.Blend(UiTheme.Accent, UiTheme.AccentHover, h));
            case ButtonKind.Danger:
                var dangerFill = UiTheme.Blend(parent, UiTheme.Danger, pressed ? 0.3F : 0.08F + 0.14F * h);
                return (dangerFill, UiTheme.Blend(parent, UiTheme.Danger, 0.55F), UiTheme.Blend(UiTheme.Danger, Color.White, 0.15F * h));
            default:
                var fill = pressed ? UiTheme.Blend(UiTheme.Surface, UiTheme.Background, 0.4F) : UiTheme.Blend(UiTheme.Surface, UiTheme.SurfaceHover, h);
                return (fill, UiTheme.Blend(UiTheme.Border, UiTheme.Accent, 0.55F * h), UiTheme.Text);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) animation.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Pill-shaped switch that keeps CheckBox semantics (Checked/CheckedChanged/keyboard).</summary>
internal sealed class ToggleSwitch : CheckBox
{
    private readonly System.Windows.Forms.Timer animation = new() { Interval = 15 };
    private float position;

    public ToggleSwitch(string text)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        Text = text;
        Font = UiTheme.Body;
        ForeColor = UiTheme.Text;
        Cursor = Cursors.Hand;
        AutoSize = true;
        Margin = new Padding(0, 4, 24, 4);
        animation.Tick += (_, _) =>
        {
            float target = Checked ? 1F : 0F;
            position += (target - position) * 0.3F;
            if (Math.Abs(target - position) < 0.02F) { position = target; animation.Stop(); }
            Invalidate();
        };
    }

    public override Size GetPreferredSize(Size proposedSize)
    {
        var text = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine);
        int trackWidth = UiTheme.ScaleLogical(this, 36), trackHeight = UiTheme.ScaleLogical(this, 20);
        return new Size(trackWidth + UiTheme.ScaleLogical(this, 10) + text.Width + 2, Math.Max(trackHeight, text.Height) + UiTheme.ScaleLogical(this, 6));
    }

    protected override void OnCreateControl()
    {
        base.OnCreateControl();
        position = Checked ? 1F : 0F;
    }

    protected override void OnCheckedChanged(EventArgs e)
    {
        if (IsHandleCreated && Visible && FindForm()?.Opacity != 0) animation.Start();
        else position = Checked ? 1F : 0F;
        base.OnCheckedChanged(e);
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        var graphics = pevent.Graphics;
        Color parent = Parent?.BackColor ?? UiTheme.Background;
        if (parent.A < 255) parent = UiTheme.Background;
        graphics.Clear(parent);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        int trackWidth = UiTheme.ScaleLogical(this, 36), trackHeight = UiTheme.ScaleLogical(this, 20);
        var track = new RectangleF(1, (Height - trackHeight) / 2F, trackWidth - 2, trackHeight);
        Color off = UiTheme.Surface, on = UiTheme.Accent;
        Color trackColor = UiTheme.Blend(off, on, position);
        if (!Enabled) trackColor = UiTheme.Blend(trackColor, parent, 0.55F);
        using (var path = UiTheme.RoundedRect(track, trackHeight / 2F))
        {
            using var brush = new SolidBrush(trackColor);
            graphics.FillPath(brush, path);
            using var pen = new Pen(UiTheme.Blend(UiTheme.Border, on, position));
            graphics.DrawPath(pen, path);
        }
        float knobSize = trackHeight - UiTheme.ScaleLogical(this, 6);
        float knobX = track.X + UiTheme.ScaleLogical(this, 3) + (track.Width - knobSize - UiTheme.ScaleLogical(this, 6)) * position;
        var knob = new RectangleF(knobX, track.Y + (trackHeight - knobSize) / 2F, knobSize, knobSize);
        if (position > 0.05F && Enabled)
        {
            using var glow = new SolidBrush(Color.FromArgb((int)(60 * position), UiTheme.AccentHover));
            graphics.FillEllipse(glow, RectangleF.Inflate(knob, 3, 3));
        }
        using (var knobBrush = new SolidBrush(Enabled ? (position > 0.5F ? UiTheme.Background : UiTheme.Text) : UiTheme.TextDim))
            graphics.FillEllipse(knobBrush, knob);
        if (Focused && ShowFocusCues)
        {
            using var ring = UiTheme.RoundedRect(RectangleF.Inflate(track, 2, 2), trackHeight / 2F + 2);
            using var pen = new Pen(Color.FromArgb(150, UiTheme.Accent)) { DashStyle = DashStyle.Dot };
            graphics.DrawPath(pen, ring);
        }
        var textBounds = new Rectangle(trackWidth + UiTheme.ScaleLogical(this, 10), 0, Width - trackWidth - UiTheme.ScaleLogical(this, 10), Height);
        TextRenderer.DrawText(graphics, Text, Font, textBounds, Enabled ? ForeColor : UiTheme.TextDim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) animation.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Double-buffered rounded card. BackColor is the card fill so child controls inherit it; corners show the parent colour.</summary>
internal class RoundedPanel : Panel
{
    private Color borderColor = UiTheme.Border;
    private Color? stripe;
    private int radius = 12;

    public RoundedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = UiTheme.Card;
        Padding = new Padding(16);
        Margin = Padding.Empty;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get => borderColor; set { borderColor = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? AccentStripe { get => stripe; set { stripe = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Radius { get => radius; set { radius = value; Invalidate(); } }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var graphics = e.Graphics;
        Color parent = Parent?.BackColor ?? UiTheme.Background;
        if (parent.A < 255) parent = UiTheme.Background;
        graphics.Clear(parent);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(0.5F, 0.5F, Width - 1F, Height - 1F);
        using var path = UiTheme.RoundedRect(bounds, UiTheme.ScaleLogical(this, radius));
        using (var fill = new SolidBrush(BackColor)) graphics.FillPath(fill, path);
        if (stripe is { } accent)
        {
            var state = graphics.Save();
            graphics.SetClip(path);
            using var stripeBrush = new SolidBrush(accent);
            graphics.FillRectangle(stripeBrush, 0, 0, UiTheme.ScaleLogical(this, 4), Height);
            graphics.Restore(state);
        }
        if (borderColor.A > 0)
        {
            using var pen = new Pen(Color.FromArgb(222, borderColor));
            graphics.DrawPath(pen, path);
        }
    }
}

/// <summary>Dark owner-drawn drop-down list with a flat themed frame and chevron.</summary>
internal sealed class DarkComboBox : ComboBox
{
    public DarkComboBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        DropDownStyle = ComboBoxStyle.DropDownList;
        FlatStyle = FlatStyle.Flat;
        BackColor = UiTheme.Surface;
        ForeColor = UiTheme.Text;
        Font = UiTheme.Body;
        IntegralHeight = false;
        MaxDropDownItems = 10;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows 10 1809+ dark combo theme for the native parts; the frame is still overpainted below.
        UiTheme.SetNativeTheme(Handle, "DarkMode_CFD");
        ItemHeight = UiTheme.ScaleLogical(this, 24);
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        ItemHeight = UiTheme.ScaleLogical(this, 24);
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0;
        bool selected = (e.State & DrawItemState.Selected) != 0 && !edit;
        Color background = selected ? UiTheme.Blend(UiTheme.Surface, UiTheme.Accent, 0.28F) : UiTheme.Surface;
        using (var fill = new SolidBrush(background)) e.Graphics.FillRectangle(fill, e.Bounds);
        string text = e.Index >= 0 && e.Index < Items.Count
            ? (GetItemText(Items[e.Index]) ?? "")
            : edit && SelectedItem is not null ? (GetItemText(SelectedItem) ?? "") : "";
        var bounds = new Rectangle(e.Bounds.X + UiTheme.ScaleLogical(this, 8), e.Bounds.Y, e.Bounds.Width - UiTheme.ScaleLogical(this, 10), e.Bounds.Height);
        TextRenderer.DrawText(e.Graphics, text, Font, bounds, Enabled ? UiTheme.Text : UiTheme.TextDim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (!IsHandleCreated) return;
        if (m.Msg == 0x000F /* WM_PAINT */)
        {
            using var graphics = Graphics.FromHwnd(Handle);
            PaintChrome(graphics);
        }
        else if ((m.Msg == 0x0317 /* WM_PRINT */ || m.Msg == 0x0318 /* WM_PRINTCLIENT */) && m.WParam != IntPtr.Zero)
        {
            // DrawToBitmap and some theme transitions print through an HDC instead of WM_PAINT;
            // without this the native white frame and arrow block would show up there.
            using var graphics = Graphics.FromHdc(m.WParam);
            PaintChrome(graphics);
        }
    }

    protected override void OnDropDown(EventArgs e)
    {
        base.OnDropDown(e);
        var info = new ComboBoxInfo { Size = Marshal.SizeOf<ComboBoxInfo>() };
        try
        {
            if (GetComboBoxInfo(Handle, ref info) && info.List != IntPtr.Zero) UiTheme.SetNativeTheme(info.List, "DarkMode_Explorer");
        }
        catch (EntryPointNotFoundException) { }
    }

    /// <summary>Paints the themed frame and chevron over the native (light) frame and drop-down button.</summary>
    private void PaintChrome(Graphics graphics)
    {
        graphics.SmoothingMode = SmoothingMode.None;
        int arrowWidth = Math.Max(SystemInformation.VerticalScrollBarWidth + 2, UiTheme.ScaleLogical(this, 26));
        var arrow = new Rectangle(Width - arrowWidth - 1, 1, arrowWidth, Height - 2);
        using (var fill = new SolidBrush(UiTheme.Surface)) graphics.FillRectangle(fill, arrow);
        // Cover the 2px native 3D/flat edge on every side, then draw the themed 1px frame.
        using (var edge = new Pen(UiTheme.Surface, 2F))
            graphics.DrawRectangle(edge, 1, 1, Width - 3, Height - 3);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float cx = arrow.X + arrow.Width / 2F, cy = arrow.Y + arrow.Height / 2F, s = UiTheme.ScaleLogical(this, 4);
        using (var pen = new Pen(Enabled ? UiTheme.TextMuted : UiTheme.TextDim, 1.6F))
            graphics.DrawLines(pen, new[] { new PointF(cx - s, cy - s / 2), new PointF(cx, cy + s / 2), new PointF(cx + s, cy - s / 2) });
        graphics.SmoothingMode = SmoothingMode.None;
        using var border = new Pen(Focused || DroppedDown ? UiTheme.Accent : UiTheme.Border);
        graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComboBoxInfo
    {
        public int Size;
        public NativeRect Item;
        public NativeRect Button;
        public int ButtonState;
        public IntPtr Combo;
        public IntPtr EditItem;
        public IntPtr List;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetComboBoxInfo(IntPtr hwnd, ref ComboBoxInfo info);
}

/// <summary>Flat segmented tab strip with an accent underline (replaces the light native TabControl).</summary>
internal sealed class DarkTabs : UserControl
{
    private readonly FlowLayoutPanel header = new() { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Margin = Padding.Empty, Padding = new Padding(4, 0, 0, 0) };
    private readonly Panel body = new() { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
    private readonly List<(TabHeader Header, Control Page)> pages = new();
    private int selected = -1;

    public event EventHandler? SelectedIndexChanged;

    public DarkTabs()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = UiTheme.Card;
        Controls.Add(body);
        Controls.Add(header);
    }

    public int AddPage(string title, Control page)
    {
        int index = pages.Count;
        var tab = new TabHeader(title);
        tab.Click += (_, _) => SelectedIndex = index;
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        body.Controls.Add(page);
        header.Controls.Add(tab);
        pages.Add((tab, page));
        if (selected < 0) SelectedIndex = 0;
        return index;
    }

    public void SetTitle(int index, string title)
    {
        if (index < 0 || index >= pages.Count) return;
        if (StringComparer.Ordinal.Equals(pages[index].Header.Text, title)) return;
        pages[index].Header.Text = title;
        header.PerformLayout();
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => selected;
        set
        {
            if (value < 0 || value >= pages.Count || value == selected) return;
            selected = value;
            for (int index = 0; index < pages.Count; index++)
            {
                pages[index].Header.Selected = index == value;
                pages[index].Page.Visible = index == value;
            }
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class TabHeader : Control
    {
        private bool selectedTab;
        private bool hot;

        public TabHeader(string text)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Text = text;
            Font = UiTheme.BodyBold;
            Cursor = Cursors.Hand;
            AutoSize = true;
            Margin = new Padding(0, 0, 18, 0);
            TabStop = true;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool Selected { get => selectedTab; set { if (selectedTab == value) return; selectedTab = value; Invalidate(); } }

        public override Size GetPreferredSize(Size proposedSize)
        {
            var text = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.SingleLine);
            return new Size(text.Width + UiTheme.ScaleLogical(this, 8), text.Height + UiTheme.ScaleLogical(this, 14));
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Parent?.PerformLayout(); Invalidate(); }
        protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty); base.OnKeyDown(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            Color parent = Parent?.BackColor ?? UiTheme.Card;
            e.Graphics.Clear(parent);
            Color color = selectedTab ? UiTheme.AccentHover : hot ? UiTheme.Blend(UiTheme.TextMuted, UiTheme.Text, 0.6F) : UiTheme.TextMuted;
            var textBounds = new Rectangle(0, 0, Width, Height - UiTheme.ScaleLogical(this, 4));
            TextRenderer.DrawText(e.Graphics, Text, Font, textBounds, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            if (selectedTab || hot)
            {
                using var brush = new SolidBrush(selectedTab ? UiTheme.Accent : UiTheme.Border);
                e.Graphics.FillRectangle(brush, UiTheme.ScaleLogical(this, 2), Height - UiTheme.ScaleLogical(this, 3), Width - UiTheme.ScaleLogical(this, 4), UiTheme.ScaleLogical(this, 2));
            }
            if (Focused && ShowFocusCues)
            {
                using var pen = new Pen(Color.FromArgb(140, UiTheme.Accent)) { DashStyle = DashStyle.Dot };
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
            }
        }
    }
}

/// <summary>Indeterminate progress sweep (teal into violet) for long background operations.</summary>
internal sealed class ActivityBar : Control
{
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 16 };
    private float phase;

    public ActivityBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 8;
        timer.Tick += (_, _) => { phase = (phase + 0.012F) % 1.4F; Invalidate(); };
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) timer.Start(); else timer.Stop();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Visible) timer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 4 || Height <= 4) return;
        var graphics = e.Graphics;
        graphics.Clear(Parent?.BackColor ?? UiTheme.Background);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0, 0, Width - 1, Height - 1);
        using var trackPath = UiTheme.RoundedRect(track, Height / 2F);
        using (var fill = new SolidBrush(UiTheme.Surface)) graphics.FillPath(fill, trackPath);
        float segment = Width * 0.32F;
        float x = (phase - 0.2F) * Width;
        var sweep = new RectangleF(x, 0, segment, Height - 1);
        if (sweep.Width <= 1) return;
        var state = graphics.Save();
        graphics.SetClip(trackPath);
        using (var brush = new LinearGradientBrush(new RectangleF(sweep.X - 1, 0, sweep.Width + 2, Height), Color.FromArgb(0, UiTheme.Accent), UiTheme.Violet, LinearGradientMode.Horizontal))
        {
            var blend = new ColorBlend
            {
                Colors = [Color.FromArgb(0, UiTheme.Accent), UiTheme.Accent, UiTheme.Violet, Color.FromArgb(0, UiTheme.Violet)],
                Positions = [0F, 0.35F, 0.75F, 1F]
            };
            brush.InterpolationColors = blend;
            using var path = UiTheme.RoundedRect(sweep, Height / 2F);
            graphics.FillPath(brush, path);
        }
        graphics.Restore(state);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}

internal enum DialogKind { Info, Success, Warning, Error, Question }

/// <summary>Dark replacement for MessageBox, so every prompt matches the application theme.</summary>
internal static class VaultDialog
{
    public static DialogResult Show(IWin32Window? owner, string text, string caption, DialogKind kind = DialogKind.Info,
        MessageBoxButtons buttons = MessageBoxButtons.OK, bool defaultToSecondButton = false)
    {
        using var form = new MessageForm(text, caption, kind, buttons, defaultToSecondButton, owner is null);
        return owner is null ? form.ShowDialog() : form.ShowDialog(owner);
    }

    internal static ChromeForm CreatePreview() =>
        new MessageForm("即将恢复「双屏工作区」中的 42 个图标。\n\n恢复前会自动备份当前布局，之后可以随时撤回。",
            "恢复桌面图标布局", DialogKind.Question, MessageBoxButtons.YesNo, false, false);

    private sealed class MessageForm : ChromeForm
    {
        public MessageForm(string text, string caption, DialogKind kind, MessageBoxButtons buttons, bool defaultSecond, bool standalone)
        {
            SuspendLayout();
            Text = caption;
            StartPosition = standalone ? FormStartPosition.CenterScreen : FormStartPosition.CenterParent;
            ShowInTaskbar = standalone;
            TopMost = standalone;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            MinimumSize = new Size(410, 0);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2, RowCount = 2, BackColor = UiTheme.Background,
                Padding = new Padding(24, 24, 24, 20), Margin = Padding.Empty
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.Controls.Add(new GlyphBadge(kind) { Margin = new Padding(0, 2, 16, 0) }, 0, 0);
            var message = UiTheme.MakeLabel(text, UiTheme.Body, UiTheme.Text);
            message.MaximumSize = new Size(480, 0);
            message.Margin = new Padding(0, 4, 0, 0);
            root.Controls.Add(message, 1, 0);

            var actions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Dock = DockStyle.Fill, BackColor = UiTheme.Background, Margin = new Padding(0, 20, 0, 0) };
            VaultButton first, second;
            switch (buttons)
            {
                case MessageBoxButtons.YesNo:
                    first = new VaultButton("继续", kind == DialogKind.Warning ? ButtonKind.Warning : ButtonKind.Primary) { DialogResult = DialogResult.Yes, Margin = Padding.Empty };
                    second = new VaultButton("取消") { DialogResult = DialogResult.No, Margin = new Padding(0, 0, 10, 0) };
                    actions.Controls.AddRange([first, second]);
                    AcceptButton = defaultSecond ? second : first;
                    CancelButton = second;
                    break;
                case MessageBoxButtons.OKCancel:
                    first = new VaultButton("确定", ButtonKind.Primary) { DialogResult = DialogResult.OK, Margin = Padding.Empty };
                    second = new VaultButton("取消") { DialogResult = DialogResult.Cancel, Margin = new Padding(0, 0, 10, 0) };
                    actions.Controls.AddRange([first, second]);
                    AcceptButton = defaultSecond ? second : first;
                    CancelButton = second;
                    break;
                default:
                    first = new VaultButton("确定", ButtonKind.Primary) { DialogResult = DialogResult.OK, Margin = Padding.Empty, MinimumSize = new Size(96, 34) };
                    actions.Controls.Add(first);
                    AcceptButton = first;
                    CancelButton = first;
                    break;
            }
            root.Controls.Add(actions, 0, 1);
            root.SetColumnSpan(actions, 2);
            Controls.Add(root);
            ActiveControl = (Control?)AcceptButton;
            ResumeLayout(false);
            PerformLayout();
        }
    }

    private sealed class GlyphBadge : Control
    {
        private readonly DialogKind kind;

        public GlyphBadge(DialogKind kind)
        {
            this.kind = kind;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Size = new Size(44, 44);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(Parent?.BackColor ?? UiTheme.Background);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color color = kind switch
            {
                DialogKind.Success => UiTheme.Accent,
                DialogKind.Warning => UiTheme.Amber,
                DialogKind.Error => UiTheme.Danger,
                DialogKind.Question => UiTheme.Violet,
                _ => UiTheme.Sky
            };
            string glyph = kind switch
            {
                DialogKind.Success => "✓",
                DialogKind.Warning => "!",
                DialogKind.Error => "×",
                DialogKind.Question => "?",
                _ => "i"
            };
            var circle = new RectangleF(1, 1, Width - 3, Height - 3);
            using (var fill = new SolidBrush(UiTheme.Blend(UiTheme.Background, color, 0.18F))) graphics.FillEllipse(fill, circle);
            using (var pen = new Pen(color, 1.6F)) graphics.DrawEllipse(pen, circle);
            TextRenderer.DrawText(graphics, glyph, UiTheme.For(this).Glyph, ClientRectangle, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }
}
