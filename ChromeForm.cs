using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>Client-drawn chrome. The title and the resize gutters have no child HWNDs.</summary>
internal class ChromeForm : Form
{
    internal const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
        HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int WM_GETMINMAXINFO = 0x24, WM_NCCALCSIZE = 0x83, WM_NCHITTEST = 0x84,
        WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONDBLCLK = 0xA3;
    private enum CaptionAction { None, Close, Maximize, Minimize }
    private readonly bool resizable, showCaption, minimize;
    private CaptionAction hot, down;
    private Point? dragOrigin;
    private (Size Size, int Radius) outline;
    private bool offline, scaled;
    protected virtual string? CaptionBadge => null;

    internal ChromeForm(bool resizable = false, bool showCaption = true, bool minimize = false)
    {
        this.resizable = resizable;
        this.showCaption = showCaption;
        this.minimize = minimize;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = resizable;
        MinimizeBox = minimize;
        Icon = AppIcon.Shared;
        UiTheme.StyleForm(this);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Padding = showCaption ? new Padding(7, resizable ? 49 : 45, 7, 7) : new Padding(1);
    }

    protected override bool ShowWithoutActivation => offline || base.ShowWithoutActivation;

    internal void PrepareOfflinePreview()
    {
        offline = true;
        ShowInTaskbar = false;
        TopMost = false;
        Opacity = 0;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-30000, -30000);
    }

    private int Px(int value) => UiTheme.ScaleLogical(this, value);
    internal int CaptionHeight => showCaption ? Px(resizable ? 49 : 45) : 0;
    internal int CornerRadius => Px(showCaption && resizable ? 15 : 13);
    private bool Maximized => WindowState == FormWindowState.Maximized;
    private int Grip => resizable && !Maximized ? Px(7) : 0;
    private int ButtonWidth => Px(46);
    private int ButtonCount => (ControlBox ? 1 : 0) + (resizable ? 1 : 0) + (minimize ? 1 : 0);
    private int ButtonsLeft => Width - Px(8) - ButtonWidth * ButtonCount;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (offline) cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW, no glass margins on Windows 10
            if (resizable) cp.Style |= 0x10000; // WS_MAXIMIZEBOX
            if (minimize) cp.Style |= 0x20000; // WS_MINIMIZEBOX
            return cp;
        }
    }

    internal static Rectangle MaximizeBounds(Rectangle monitor, Rectangle work) =>
        new(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height);

    internal static int HitTest(Size size, Point location, int grip, int captionHeight, int buttonsLeft,
        bool resizable, bool maximized)
    {
        var (x, y) = (location.X, location.Y);
        if (resizable && !maximized)
        {
            bool left = x < grip, right = x >= size.Width - grip;
            if (y < grip) return left ? HTTOPLEFT : right ? HTTOPRIGHT : HTTOP;
            if (y >= size.Height - grip) return left ? HTBOTTOMLEFT : right ? HTBOTTOMRIGHT : HTBOTTOM;
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
        }
        return y < captionHeight && x < buttonsLeft ? HTCAPTION : HTCLIENT;
    }

    private static Point ScreenPoint(nint packed) =>
        new(unchecked((short)(long)packed), unchecked((short)((long)packed >> 16)));

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_NCCALCSIZE:
                // Keep native move/size semantics, but reserve no system non-client pixels.
                m.Result = 0;
                return;
            case WM_GETMINMAXINFO when resizable:
                base.WndProc(ref m); // preserve WinForms MinimumSize tracking
                var monitor = MonitorFromWindow(m.HWnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (monitor != 0 && GetMonitorInfo(monitor, ref info))
                {
                    var limits = Marshal.PtrToStructure<MinMaxInfo>(m.LParam);
                    var target = MaximizeBounds(info.Monitor.Bounds, info.Work.Bounds);
                    limits.MaxPosition = target.Location;
                    limits.MaxSize = target.Size;
                    Marshal.StructureToPtr(limits, m.LParam, false);
                }
                return;
            case WM_NCHITTEST when showCaption:
                m.Result = HitTest(ClientSize, PointToClient(ScreenPoint(m.LParam)), Grip,
                    CaptionHeight, ButtonsLeft, resizable, Maximized);
                return;
            case WM_NCLBUTTONDBLCLK when m.WParam == HTCAPTION:
                if (resizable) ToggleMaximize();
                m.Result = 0;
                return;
            case WM_NCLBUTTONDOWN when m.WParam == HTCAPTION && Maximized && resizable:
                dragOrigin = ScreenPoint(m.LParam);
                Capture = true;
                m.Result = 0;
                return;
        }
        base.WndProc(ref m);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (resizable)
        {
            // Apply WS_THICKFRAME only to the HWND. Including it in CreateParams
            // makes WinForms add a second non-client inset to the restore size.
            const int GWL_STYLE = -16, WS_THICKFRAME = 0x40000;
            SetWindowLong(Handle, GWL_STYLE, GetWindowLong(Handle, GWL_STYLE) | WS_THICKFRAME);
        }
        RefreshChrome();
    }

    protected override void OnLoad(EventArgs e)
    {
        // The preview multiplier simulates the complete DPI layout pass, including margins,
        // fixed table rows and columns. Per-monitor scaling remains owned by WinForms.
        if (!scaled && showCaption && UiTheme.PreviewScale != 1F)
        {
            scaled = true;
            var scale = UiTheme.PreviewScale;
            var target = Size.Round(new SizeF(Width * scale, Height * scale));
            Scale(new SizeF(scale, scale));
            if (!AutoSize)
            {
                MinimumSize = target;
                Size = target;
            }
        }
        RefreshChrome();
        base.OnLoad(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        RefreshChrome();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        RefreshChrome();
    }

    private void RefreshChrome()
    {
        if (!IsHandleCreated || Disposing || IsDisposed || WindowState == FormWindowState.Minimized) return;
        int inset = resizable ? Grip : showCaption ? Px(7) : 1;
        var padding = new Padding(inset, showCaption ? CaptionHeight : inset, inset, inset);
        if (Padding != padding) Padding = padding;
        UpdateOutline(Maximized);
    }

    internal void UpdateOutline(bool maximized)
    {
        if (Width < 2 || Height < 2) return;
        int radius = maximized ? 0 : CornerRadius;
        if (outline == (Size, radius)) return;
        outline = (Size, radius);
        if (maximized) ReplaceRegion(null);
        else
        {
            using var path = UiTheme.RoundedRect(ClientRectangle, radius);
            ReplaceRegion(new Region(path));
        }
        Invalidate();
    }

    private void ReplaceRegion(Region? next)
    {
        var previous = Region;
        if (ReferenceEquals(previous, next)) return;
        Region = next;
        previous?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) ReplaceRegion(null);
        base.Dispose(disposing);
    }

    private Rectangle ButtonRect(CaptionAction action)
    {
        if (!showCaption || action == CaptionAction.None ||
            (action == CaptionAction.Close && !ControlBox) ||
            (action == CaptionAction.Maximize && !resizable) ||
            (action == CaptionAction.Minimize && !minimize)) return Rectangle.Empty;
        int index = action switch { CaptionAction.Close => 1, CaptionAction.Maximize => 2, _ => ButtonCount };
        int y = Px(8);
        return new Rectangle(Width - Px(8) - index * ButtonWidth, y, ButtonWidth, CaptionHeight - y * 2);
    }

    private CaptionAction ButtonAt(Point point)
    {
        for (var action = CaptionAction.Close; action <= CaptionAction.Minimize; action++)
            if (ButtonRect(action).Contains(point)) return action;
        return CaptionAction.None;
    }

    private void SetHot(CaptionAction action)
    {
        if (hot == action) return;
        hot = action;
        Invalidate(new Rectangle(ButtonsLeft, 0, Width - ButtonsLeft, CaptionHeight));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!showCaption) return;
        if (dragOrigin is Point start && Capture && e.Button == MouseButtons.Left)
        {
            var cursor = PointToScreen(e.Location);
            var threshold = SystemInformation.DragSize;
            if (Math.Abs(cursor.X - start.X) < threshold.Width / 2 &&
                Math.Abs(cursor.Y - start.Y) < threshold.Height / 2) return;
            double ratio = Math.Clamp((start.X - Left) / (double)Width, 0, 1);
            int y = Math.Clamp(start.Y - Top, Px(8), CaptionHeight - Px(8));
            Capture = false;
            WindowState = FormWindowState.Normal;
            Location = new Point(cursor.X - (int)Math.Round(Width * ratio), cursor.Y - y);
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, (cursor.Y << 16) | (cursor.X & 0xFFFF));
            return;
        }
        SetHot(ButtonAt(e.Location));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetHot(CaptionAction.None);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!showCaption || e.Button != MouseButtons.Left) return;
        down = ButtonAt(e.Location);
        if (down != CaptionAction.None)
        {
            Capture = true;
            Invalidate(ButtonRect(down));
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture)
        {
            dragOrigin = null;
            if (down != CaptionAction.None) Invalidate(ButtonRect(down));
            down = CaptionAction.None;
        }
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var action = down;
        base.OnMouseUp(e);
        if (!showCaption || e.Button != MouseButtons.Left) return;
        Capture = false;
        if (ButtonAt(e.Location) != action) return;
        switch (action)
        {
            case CaptionAction.Close: Close(); break;
            case CaptionAction.Maximize: ToggleMaximize(); break;
            case CaptionAction.Minimize: WindowState = FormWindowState.Minimized; break;
        }
    }

    private void ToggleMaximize() => WindowState = Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        if (showCaption) Invalidate(new Rectangle(0, 0, Width, CaptionHeight));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (Width < 3 || Height < 3) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (showCaption) DrawCaption(g);
        if (Maximized) return;
        using var edge = UiTheme.RoundedRect(new RectangleF(.5F, .5F, Width - 2F, Height - 2F), CornerRadius - .75F);
        using var pen = new Pen(UiTheme.Blend(UiTheme.Border, UiTheme.TextMuted, .28F), 1);
        g.DrawPath(pen, edge);
    }

    private void DrawCaption(Graphics g)
    {
        int h = CaptionHeight;
        using var surface = new SolidBrush(UiTheme.Blend(UiTheme.Background, UiTheme.Card, .52F));
        g.FillRectangle(surface, 0, 0, Width, h);
        using var rule = new Pen(Color.FromArgb(165, UiTheme.Border));
        g.DrawLine(rule, 0, h - 1, Width, h - 1);
        int iconSize = Px(24), x = Px(19);
        g.DrawIcon(AppIcon.Shared, new Rectangle(x, (h - iconSize) / 2, iconSize, iconSize));
        x += iconSize + Px(10);
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        int width = TextRenderer.MeasureText(g, Text, UiTheme.Subheading, Size.Empty, flags).Width;
        TextRenderer.DrawText(g, Text, UiTheme.Subheading, new Rectangle(x, 0, Math.Max(0, ButtonsLeft - x), h),
            UiTheme.Text, flags | TextFormatFlags.EndEllipsis);
        x += width + Px(14);
        if (CaptionBadge is string badge && x + Px(74) < ButtonsLeft)
        {
            int badgeHeight = Px(22);
            var rect = new Rectangle(x, (h - badgeHeight) / 2, Px(64), badgeHeight);
            using var path = UiTheme.RoundedRect(rect, badgeHeight / 2F);
            using var tint = new SolidBrush(Color.FromArgb(31, UiTheme.Accent));
            g.FillPath(tint, path);
            TextRenderer.DrawText(g, badge, UiTheme.Mono, rect, UiTheme.Accent, flags | TextFormatFlags.HorizontalCenter);
        }
        for (var action = CaptionAction.Close; action <= CaptionAction.Minimize; action++)
        {
            var rect = ButtonRect(action);
            if (rect.IsEmpty) continue;
            if (action == hot)
            {
                Color fill = action == CaptionAction.Close ? Color.FromArgb(201, 62, 85) : UiTheme.SurfaceHover;
                using var hover = new SolidBrush(action == down ? UiTheme.Blend(fill, Color.Black, .22F) : fill);
                using var path = UiTheme.RoundedRect(Rectangle.Inflate(rect, -1, 0), Px(7));
                g.FillPath(hover, path);
            }
            float cx = rect.Left + rect.Width / 2, cy = rect.Top + rect.Height / 2, d = Px(5);
            using var line = new Pen(action == hot ? Color.White : UiTheme.Text, Math.Max(1.2F, Px(14) / 10F))
                { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            if (action == CaptionAction.Minimize) g.DrawLine(line, cx - d, cy, cx + d, cy);
            else if (action == CaptionAction.Close)
            {
                g.DrawLine(line, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(line, cx - d, cy + d, cx + d, cy - d);
            }
            else if (Maximized)
            {
                float gap = Px(3);
                g.DrawRectangle(line, cx - d, cy - d + gap, d * 2 - gap, d * 2 - gap);
                g.DrawLines(line, new PointF[] { new(cx - d + gap, cy - d + gap), new(cx - d + gap, cy - d),
                    new(cx + d, cy - d), new(cx + d, cy + d - gap), new(cx + d - gap, cy + d - gap) });
            }
            else g.DrawRectangle(line, cx - d, cy - d, 2 * d, 2 * d);
        }
    }

    internal void SavePreviewPng(string path)
    {
        PerformLayout();
        _ = Handle;
        RefreshChrome();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        // GDI controls do not reliably set alpha during WM_PRINT. Make the client opaque
        // first, then apply the very same window region to a transparent ARGB destination.
        using var source = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        DrawToBitmap(source, ClientRectangle);
        using var result = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(result))
        {
            if (Region != null) g.SetClip(Region, CombineMode.Replace);
            g.DrawImageUnscaled(source, 0, 0);
        }
        result.Save(path, ImageFormat.Png);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public Point Reserved; public Size MaxSize; public Point MaxPosition; public Size MinTrackSize, MaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hwnd, int index, int style);
}
