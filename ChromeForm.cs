using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DesktopLayoutVault;

/// <summary>Client-drawn chrome. The title and the resize gutters have no child HWNDs.</summary>
internal partial class ChromeForm : Form
{
    internal const int HTCLIENT = 1, HTCAPTION = 2, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
        HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const int GWL_STYLE = -16, WS_THICKFRAME = 0x40000;
    private const int WM_GETMINMAXINFO = 0x24, WM_GETOBJECT = 0x3D, WM_STYLECHANGING = 0x7C,
        WM_NCCALCSIZE = 0x83, WM_NCHITTEST = 0x84,
        WM_NCPAINT = 0x85, WM_NCACTIVATE = 0x86, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONDBLCLK = 0xA3;
    private enum CaptionAction { None, Close, Maximize, Minimize }
    private readonly bool resizable, showCaption, minimize;
    private CaptionAction hot, down;
    private Point? dragOrigin;
    private (Size Size, int Radius) outline;
    private bool offline, dpiAutoScaled, previewScaled;
    private float designDpi = 96F;
    private Size requestedMinimum;
    private CaptionProvider? captionProvider;
    private int handleThreadId;
    private bool HasLiveHandle => handleThreadId == Environment.CurrentManagedThreadId &&
        IsHandleCreated && !Disposing && !IsDisposed;
    private Action<string>? observeProviderCall;
    private Action<IRawElementProviderSimple, int>? observeDisconnect;
    protected bool IsOfflinePreview => offline;
    internal bool CaptionActive { get; private set; }
    internal bool HasHotButton => hot != CaptionAction.None;
    protected virtual string? CaptionBadge => null;

    internal ChromeForm(bool resizable = false, bool showCaption = true, bool minimize = false)
    {
        this.resizable = resizable;
        this.showCaption = showCaption;
        this.minimize = minimize;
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

    // WinForms caps a live window's minimum at the current work area. Offline
    // renders must also exercise larger sizes than the build host's screen.
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public override Size MinimumSize
    {
        get => offline ? requestedMinimum : base.MinimumSize;
        set
        {
            base.MinimumSize = value;
            requestedMinimum = value;
        }
    }

    internal void PrepareOfflinePreview(float designDpi = 96F)
    {
        offline = true;
        this.designDpi = designDpi;
        ShowInTaskbar = false;
        TopMost = false;
        Opacity = 0;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(-30000, -30000);
    }

    private int Px(int value) => UiTheme.ScaleLogical(this, value);
    internal int CaptionHeight => showCaption ? Px(resizable ? 49 : 45) : 0;
    internal static bool UsesNativeDwmCorners(int osBuild, bool offlinePreview) => osBuild >= 22000 && !offlinePreview;
    private bool NativeCorners => UsesNativeDwmCorners(Environment.OSVersion.Version.Build, offline);
    internal int CornerRadius => Px(NativeCorners ? 8 : showCaption && resizable ? 15 : 13);
    private bool Maximized => WindowState == FormWindowState.Maximized;
    private int Grip => resizable && !Maximized ? Px(7) : 0;
    private int ButtonWidth => Px(46);
    private int ButtonCount => !ControlBox || !showCaption ? 0 : 1 + (resizable ? 1 : 0) + (minimize ? 1 : 0);
    private int ButtonsLeft => Width - Px(8) - ButtonWidth * ButtonCount;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            if (offline) cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            if (!NativeCorners) cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            if (showCaption && ControlBox) cp.Style |= 0x80000; // WS_SYSMENU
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

    internal static nint PackScreenPoint(Point cursor) =>
        unchecked((nint)(((uint)(ushort)cursor.Y << 16) | (ushort)cursor.X));

    internal int RestoreDragOffset(double ratio)
    {
        int left = Grip + Px(12);
        return Math.Clamp((int)Math.Round(Width * ratio), left, Math.Max(left, ButtonsLeft - Px(16)));
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_GETOBJECT when (int)m.LParam == RootObjectId && HasLiveHandle && ButtonCount > 0:
                // WinForms' default UIA fragment only enumerates real child HWNDs.
                captionProvider ??= new CaptionProvider(this, m.HWnd);
                m.Result = UiaReturnRawElementProvider(m.HWnd, m.WParam, m.LParam, captionProvider);
                return;
            case WM_STYLECHANGING when resizable && (int)m.WParam == GWL_STYLE:
                // WinForms rebuilds GWL_STYLE from CreateParams on first show and
                // subsequent style updates. Keep the HWND-only sizing bit intact.
                base.WndProc(ref m);
                const int styleNew = sizeof(uint); // STYLESTRUCT.styleNew follows styleOld
                Marshal.WriteInt32(m.LParam, styleNew, Marshal.ReadInt32(m.LParam, styleNew) | WS_THICKFRAME);
                return;
            case WM_NCACTIVATE:
                // Never let the classic frame renderer draw into our window DC.
                CaptionActive = m.WParam != 0;
                Invalidate();
                m.Result = 1;
                return;
            case WM_NCPAINT:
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
        handleThreadId = Environment.CurrentManagedThreadId;
        base.OnHandleCreated(e);
        // The derived form's 96-DPI controls and absolute table styles must exist
        // before WinForms consumes the design dimensions. Never repeat on recreation.
        if (showCaption && !dpiAutoScaled)
        {
            dpiAutoScaled = true;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(designDpi, designDpi);
            AutoScaleMode = AutoScaleMode.Dpi;
            ResumeLayout(true);
        }
        UiTheme.ApplyFonts(this, DeviceDpi);
        if (resizable)
        {
            // Apply WS_THICKFRAME only to the HWND. Including it in CreateParams
            // makes WinForms add a second non-client inset to the restore size.
            if (IntPtr.Size == 8)
                SetWindowLongPtr(Handle, GWL_STYLE, GetWindowLongPtr(Handle, GWL_STYLE) | WS_THICKFRAME);
            else
                SetWindowLong32(Handle, GWL_STYLE, GetWindowLong32(Handle, GWL_STYLE) | WS_THICKFRAME);
            SetWindowPos(Handle, 0, 0, 0, 0, 0, 0x0037); // FRAMECHANGED, no move/size/z-order/activation
        }
        outline = default;
        RefreshChrome();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        var oldProvider = captionProvider;
        captionProvider = null;
        // COM can reenter WM_GETOBJECT while WinForms still reports a live handle.
        handleThreadId = 0;
        oldProvider?.Disconnect();
        base.OnHandleDestroyed(e);
    }

    protected override void OnLoad(EventArgs e)
    {
        // The preview multiplier simulates the complete DPI layout pass, including margins,
        // fixed table rows and columns. Per-monitor scaling remains owned by WinForms.
        if (!previewScaled && showCaption && UiTheme.PreviewScale != 1F)
        {
            previewScaled = true;
            var scale = UiTheme.PreviewScale;
            var target = Size.Round(new SizeF(Width * scale, Height * scale));
            var minimum = Size.Round(new SizeF(MinimumSize.Width * scale, MinimumSize.Height * scale));
            Scale(new SizeF(scale, scale));
            MinimumSize = minimum;
            if (!AutoSize) Size = target;
        }
        RefreshChrome();
        base.OnLoad(e);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        UiTheme.ApplyFonts(this, e.DeviceDpiNew);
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
        if (!IsHandleCreated || Disposing || IsDisposed || WindowState == FormWindowState.Minimized ||
            (showCaption && !dpiAutoScaled)) return;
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
        bool cornerChanged = outline.Size.IsEmpty || outline.Radius != radius;
        outline = (Size, radius);
        if (NativeCorners)
        {
            ReplaceRegion(null);
            if (cornerChanged) UiTheme.SetNativeCorners(Handle, maximized);
        }
        else if (maximized) ReplaceRegion(null);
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
        if (!showCaption || !ControlBox || action == CaptionAction.None ||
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
        if (down != CaptionAction.None && down != action) action = CaptionAction.None;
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
            Location = new Point(cursor.X - RestoreDragOffset(ratio), cursor.Y - y);
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, PackScreenPoint(cursor));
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
            SetHot(down);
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
        InvokeCaption(action);
    }

    private void InvokeCaption(CaptionAction action)
    {
        if (!Visible || !Enabled || ButtonRect(action).IsEmpty) return;
        switch (action)
        {
            case CaptionAction.Close: Close(); break;
            case CaptionAction.Maximize: ToggleMaximize(); break;
            case CaptionAction.Minimize: WindowState = FormWindowState.Minimized; break;
        }
    }

    private void ToggleMaximize() => WindowState = Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    protected override AccessibleObject CreateAccessibilityInstance() =>
        showCaption ? new ChromeAccessibility(this) : base.CreateAccessibilityInstance();

    private sealed class ChromeAccessibility : ControlAccessibleObject
    {
        private readonly ChromeForm form;
        private readonly CaptionAccessibility[] buttons;

        internal ChromeAccessibility(ChromeForm owner) : base(owner)
        {
            form = owner;
            var actions = new List<CaptionAction>();
            if (form.minimize) actions.Add(CaptionAction.Minimize);
            if (form.resizable) actions.Add(CaptionAction.Maximize);
            actions.Add(CaptionAction.Close);
            buttons = actions.Select(action => new CaptionAccessibility(form, action)).ToArray();
        }

        public override AccessibleRole Role => AccessibleRole.Window;

        // Keep the real control hierarchy accessible alongside the virtual caption buttons.
        public override int GetChildCount() => form.ButtonCount + form.Controls.Count;
        public override AccessibleObject? GetChild(int index)
        {
            if ((uint)index >= GetChildCount()) return null;
            return index < form.ButtonCount ? buttons[index] : form.Controls[index - form.ButtonCount].AccessibilityObject;
        }

        public override AccessibleObject? HitTest(int x, int y)
        {
            foreach (var button in buttons)
                if (button.Bounds.Contains(x, y)) return button;
            return base.HitTest(x, y);
        }
    }

    private const int RootObjectId = -25, AppendRuntimeId = 3;
    private const int InvokePatternId = 10000, ButtonControlTypeId = 50000;
    private const int ControlTypePropertyId = 30003, NamePropertyId = 30005, IsEnabledPropertyId = 30010,
        IsControlElementPropertyId = 30016, IsContentElementPropertyId = 30017, IsOffscreenPropertyId = 30022;
    [Flags]
    private enum ProviderOptions { ServerSideProvider = 2, UseComThreading = 0x20 }
    private enum NavigateDirection { Parent, NextSibling, PreviousSibling, FirstChild, LastChild }

    [StructLayout(LayoutKind.Sequential)]
    private struct UiaRect
    {
        public double left, top, width, height;

        internal UiaRect(Rectangle bounds) =>
            (left, top, width, height) = (bounds.X, bounds.Y, bounds.Width, bounds.Height);

        internal readonly bool Contains(double x, double y) =>
            x >= left && x < left + width && y >= top && y < top + height;
    }

    [DllImport("UIAutomationCore.dll", ExactSpelling = true)]
    private static extern nint UiaReturnRawElementProvider(nint hwnd, nint wParam, nint lParam, IRawElementProviderSimple provider);

    [DllImport("UIAutomationCore.dll", ExactSpelling = true)]
    private static extern int UiaHostProviderFromHwnd(nint hwnd, out IRawElementProviderSimple? provider);

    [DllImport("UIAutomationCore.dll", ExactSpelling = true)]
    private static extern int UiaDisconnectProvider([MarshalAs(UnmanagedType.Interface)] IRawElementProviderSimple provider);

    // UIAutomationCore.h defines independent IUnknown vtables. In particular,
    // Navigate and ElementProviderFromPoint each occupy slot 3 of their own interface.
    [ComImport, Guid("d6dd68d1-86fd-4332-8666-9abedea2d24c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRawElementProviderSimple
    {
        ProviderOptions ProviderOptions { get; }
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object? GetPatternProvider(int patternId);
        [return: MarshalAs(UnmanagedType.Struct)]
        object? GetPropertyValue(int propertyId);
        IRawElementProviderSimple? HostRawElementProvider { get; }
    }

    [ComImport, Guid("f7063da8-8359-439c-9297-bbc5299a7d87"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRawElementProviderFragment
    {
        IRawElementProviderFragment? Navigate(NavigateDirection direction);
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)]
        int[]? GetRuntimeId();
        UiaRect BoundingRectangle { get; }
        [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_UNKNOWN)]
        IRawElementProviderSimple[]? GetEmbeddedFragmentRoots();
        void SetFocus();
        IRawElementProviderFragmentRoot? FragmentRoot { get; }
    }

    [ComImport, Guid("620ce2a5-ab8f-40a9-86cb-de3c75599b58"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IRawElementProviderFragmentRoot
    {
        IRawElementProviderFragment? ElementProviderFromPoint(double x, double y);
        IRawElementProviderFragment? GetFocus();
    }

    [ComImport, Guid("54fcb24b-e18e-47a2-b4d3-eccbe77599a2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInvokeProvider
    {
        void Invoke();
    }

    // The UIA fragment supplies just the virtual buttons. The host provider
    // continues to expose the window's real child controls and window patterns.
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class CaptionProvider : StandardOleMarshalObject, IRawElementProviderSimple,
        IRawElementProviderFragment, IRawElementProviderFragmentRoot
    {
        private readonly ChromeForm form;
        private readonly ButtonProvider[] buttons;
        private IRawElementProviderSimple? host;
        private int disconnectThread;

        internal CaptionProvider(ChromeForm form, nint hwnd)
        {
            this.form = form;
            // Keep the host identity for disconnect without looking up a dying or recycled HWND.
            if (UiaHostProviderFromHwnd(hwnd, out host) < 0) host = null;
            // Resolve WinForms accessibility objects on the owning WM_GETOBJECT thread.
            var tree = form.AccessibilityObject;
            buttons = new ButtonProvider[form.ButtonCount];
            for (int i = 0; i < buttons.Length; i++)
                buttons[i] = new ButtonProvider(this, tree.GetChild(i)!, i);
        }

        internal void Disconnect()
        {
            void DisconnectOne(IRawElementProviderSimple provider)
            {
                int result = UiaDisconnectProvider(provider);
                form.observeDisconnect?.Invoke(provider, result);
            }
            try
            {
                disconnectThread = Environment.CurrentManagedThreadId;
                foreach (var button in buttons) DisconnectOne(button);
                DisconnectOne(this);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            finally
            {
                disconnectThread = 0;
                host = null;
            }
        }

        internal bool IsAvailable(bool identityOnly = false, [CallerMemberName] string member = "")
        {
            form.observeProviderCall?.Invoke(member);
            // UiaDisconnectProvider synchronously resolves the runtime ID via the fragment root
            // and host. Only this immutable identity is available to the disconnecting STA.
            return (form.captionProvider == this && form.HasLiveHandle) ||
                (identityOnly && disconnectThread == Environment.CurrentManagedThreadId);
        }

        // Only constants and provider references may be passed here. Guard live control reads in place.
        internal T? IfAvailable<T>(T? value, [CallerMemberName] string member = "") =>
            IsAvailable(member: member) ? value : default;

        internal ButtonProvider? At(int index) => IsAvailable() && (uint)index < buttons.Length ? buttons[index] : null;
        public ProviderOptions ProviderOptions => IsAvailable(identityOnly: true) ?
            ProviderOptions.ServerSideProvider | ProviderOptions.UseComThreading : default;
        public IRawElementProviderSimple? HostRawElementProvider => IsAvailable(identityOnly: true) ? host : null;
        public object? GetPatternProvider(int patternId) => IfAvailable<object>(null);
        public object? GetPropertyValue(int propertyId) => IsAvailable() && propertyId == NamePropertyId ? form.Text : null;
        public UiaRect BoundingRectangle => IfAvailable(default(UiaRect));
        public IRawElementProviderFragmentRoot? FragmentRoot => IfAvailable(this);
        public int[]? GetRuntimeId() => IfAvailable<int[]>(null);
        public IRawElementProviderSimple[]? GetEmbeddedFragmentRoots() => IfAvailable<IRawElementProviderSimple[]>(null);
        public void SetFocus() => IsAvailable(); // The caption never takes keyboard focus.
        public IRawElementProviderFragment? GetFocus() => IfAvailable<IRawElementProviderFragment>(null);
        public IRawElementProviderFragment? Navigate(NavigateDirection direction) => !IsAvailable() ? null : direction switch
        {
            NavigateDirection.FirstChild => At(0),
            NavigateDirection.LastChild => At(buttons.Length - 1),
            _ => null
        };
        public IRawElementProviderFragment? ElementProviderFromPoint(double x, double y)
        {
            if (!IsAvailable()) return null;
            foreach (var button in buttons)
                if (button.BoundingRectangle.Contains(x, y)) return button;
            return null;
        }
        internal void Invoke(AccessibleObject item)
        {
            if (!IsAvailable()) return;
            try
            {
                // The HWND can be destroyed or recreated before the callback runs.
                form.BeginInvoke(() => { if (IsAvailable()) item.DoDefaultAction(); });
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ButtonProvider(CaptionProvider root, AccessibleObject item, int index)
        : StandardOleMarshalObject, IRawElementProviderSimple, IRawElementProviderFragment, IInvokeProvider
    {
        public ProviderOptions ProviderOptions => root.IsAvailable(identityOnly: true) ?
            ProviderOptions.ServerSideProvider | ProviderOptions.UseComThreading : default;
        public IRawElementProviderSimple? HostRawElementProvider => root.IfAvailable<IRawElementProviderSimple>(null);
        public object? GetPatternProvider(int patternId) => root.IsAvailable() && patternId == InvokePatternId ? this : null;
        public object? GetPropertyValue(int propertyId) => !root.IsAvailable() ? null : propertyId switch
        {
            ControlTypePropertyId => ButtonControlTypeId,
            NamePropertyId => item.Name,
            IsEnabledPropertyId => !item.State.HasFlag(AccessibleStates.Unavailable),
            IsOffscreenPropertyId => item.Bounds.IsEmpty,
            IsControlElementPropertyId or IsContentElementPropertyId => true,
            _ => null
        };
        public UiaRect BoundingRectangle => root.IsAvailable() ? new(item.Bounds) : default;
        public IRawElementProviderFragmentRoot? FragmentRoot => root.IsAvailable(identityOnly: true) ? root : null;
        public int[]? GetRuntimeId() => root.IsAvailable(identityOnly: true) ? [AppendRuntimeId, index + 1] : null;
        public IRawElementProviderSimple[]? GetEmbeddedFragmentRoots() => root.IfAvailable<IRawElementProviderSimple[]>(null);
        public void SetFocus() => root.IsAvailable();
        public IRawElementProviderFragment? Navigate(NavigateDirection direction) => !root.IsAvailable() ? null : direction switch
        {
            NavigateDirection.Parent => root,
            NavigateDirection.NextSibling => root.At(index + 1),
            NavigateDirection.PreviousSibling => root.At(index - 1),
            _ => null
        };
        public void Invoke()
        {
            if (root.IsAvailable()) root.Invoke(item);
        }
    }

    private sealed class CaptionAccessibility(ChromeForm form, CaptionAction action) : AccessibleObject
    {
        public override string? Name
        {
            get => action switch
            {
                CaptionAction.Minimize => "最小化",
                CaptionAction.Maximize => form.Maximized ? "还原" : "最大化",
                _ => "关闭"
            };
            set { }
        }
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override AccessibleObject Parent => form.AccessibilityObject;
        public override Rectangle Bounds => form.HasLiveHandle && form.Visible && form.ControlBox &&
            form.WindowState != FormWindowState.Minimized
            ? form.RectangleToScreen(form.ButtonRect(action)) : Rectangle.Empty;
        public override AccessibleStates State =>
            Bounds.IsEmpty ? AccessibleStates.Invisible :
            !form.Enabled ? AccessibleStates.Unavailable :
            action == form.down && action == form.hot ? AccessibleStates.Pressed :
            action == form.hot ? AccessibleStates.HotTracked : AccessibleStates.None;
        public override string DefaultAction => "按下";
        public override void DoDefaultAction()
        {
            if (!Bounds.IsEmpty) form.InvokeCaption(action);
        }
    }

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
        if (Maximized || NativeCorners) return;
        using var edge = UiTheme.RoundedRect(new RectangleF(.5F, .5F, Width - 1F, Height - 1F), CornerRadius - .5F);
        using var pen = new Pen(UiTheme.Blend(UiTheme.Border, UiTheme.TextMuted, CaptionActive ? .36F : .28F), 1);
        g.DrawPath(pen, edge);
    }

    private void DrawCaption(Graphics g)
    {
        int h = CaptionHeight;
        int pad = Maximized || NativeCorners ? 0 : 1;
        // Antialiasing a full-width fill blends the first pixel column with the background.
        if (pad == 0) g.SmoothingMode = SmoothingMode.None;
        using var surface = new SolidBrush(UiTheme.Blend(UiTheme.Background, UiTheme.Card, .52F));
        g.FillRectangle(surface, pad, 0, Width - 2 * pad, h);
        using var rule = new Pen(Color.FromArgb(165, UiTheme.Border));
        g.DrawLine(rule, pad, h - 1, Width - 1 - pad, h - 1);
        if (pad == 0) g.SmoothingMode = SmoothingMode.AntiAlias;
        int iconSize = Px(24), x = Px(19);
        g.DrawIcon(AppIcon.Shared, new Rectangle(x, (h - iconSize) / 2, iconSize, iconSize));
        x += iconSize + Px(10);
        const TextFormatFlags flags = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var fonts = UiTheme.For(this);
        int width = TextRenderer.MeasureText(g, Text, fonts.Subheading, Size.Empty, flags).Width;
        TextRenderer.DrawText(g, Text, fonts.Subheading, new Rectangle(x, 0, Math.Max(0, ButtonsLeft - x), h),
            UiTheme.Text, flags | TextFormatFlags.EndEllipsis);
        x += width + Px(14);
        if (CaptionBadge is string badge && x + Px(74) < ButtonsLeft)
        {
            int badgeHeight = Px(22);
            var rect = new Rectangle(x, (h - badgeHeight) / 2, Px(64), badgeHeight);
            using var path = UiTheme.RoundedRect(rect, badgeHeight / 2F);
            using var tint = new SolidBrush(Color.FromArgb(31, UiTheme.Accent));
            g.FillPath(tint, path);
            TextRenderer.DrawText(g, badge, fonts.Mono, rect, UiTheme.Accent, flags | TextFormatFlags.HorizontalCenter);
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
            else if (!Maximized)
            {
                using var corners = UiTheme.RoundedRect(ClientRectangle, CornerRadius);
                g.SetClip(corners, CombineMode.Replace);
            }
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
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint style);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong32(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong32(nint hwnd, int index, int style);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
}
