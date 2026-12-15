using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;

namespace DesktopLayoutVault;

/// <summary>Integer screen or workspace rectangle using Left/Top/Right/Bottom without GDI bloat.</summary>
public readonly record struct WinRect(int Left, int Top, int Right, int Bottom)
{
    [JsonIgnore] public int Width => Right - Left;
    [JsonIgnore] public int Height => Bottom - Top;
    [JsonIgnore] public bool IsEmpty => Width <= 0 || Height <= 0;
    [JsonIgnore] public long Area => IsEmpty ? 0L : (long)Width * Height;

    public static WinRect FromRectangle(Rectangle rect) =>
        new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);

    public static WinRect Intersect(WinRect a, WinRect b)
    {
        int left = Math.Max(a.Left, b.Left);
        int top = Math.Max(a.Top, b.Top);
        int right = Math.Min(a.Right, b.Right);
        int bottom = Math.Min(a.Bottom, b.Bottom);
        return right > left && bottom > top ? new WinRect(left, top, right, bottom) : default;
    }

    public string FormatCompact() =>
        FormattableString.Invariant($"({Left},{Top}) {Width}×{Height}");
}

public enum WindowAnomalyKind
{
    None = 0,
    DeadlockMinus32000 = 1,
    OffscreenNoVisibleArea = 2,
    FlatBarCollapsed = 3,
    PositionDrifted = 4
}

public enum WindowRescueOutcome
{
    Rescued = 0,
    SkippedNormal = 1,
    SkippedExcluded = 2,
    SkippedCooldown = 3,
    AccessDeniedUipi = 4,
    WindowClosed = 5,
    VerificationFailed = 6,
    Failed = 7,
    HungWindow = 8,
    SkippedGameMode = 9
}

public enum HotkeyStatus
{
    Disabled = 0,
    Registered = 1,
    Conflict = 2,
    Invalid = 3,
    Error = 4
}

public sealed record HotkeyState(HotkeyStatus Status, string Hotkey, string Message);

public sealed record WindowInspectInfo(
    nint Handle,
    int ProcessId,
    string ProcessName,
    string ClassName,
    string Title,
    WinRect WindowRect,
    WinRect NormalRect,
    WinRect ExtendedFrameRect,
    nint Style,
    nint ExStyle,
    int ShowCmd,
    bool IsVisible,
    bool IsIconic,
    bool IsZoomed,
    bool IsCloaked,
    bool HasOwner,
    bool IsChild,
    bool IsOwnProcess,
    bool RestoreToMaximized = false);

public sealed record WindowEvaluation(
    WindowInspectInfo Window,
    bool Eligible,
    string? ExclusionReason,
    WindowAnomalyKind Anomaly,
    string Reason,
    WinRect? SuggestedTarget);

public sealed record WindowRescueAttempt(
    WindowRescueOutcome Outcome,
    WinRect AfterRect,
    int Win32Error,
    string Details);

public sealed record WindowRescueRecord(
    DateTimeOffset Timestamp,
    string Trigger,
    string ProcessName,
    string ClassName,
    string Title,
    WindowAnomalyKind Anomaly,
    WinRect BeforeRect,
    WinRect AfterRect,
    WindowRescueOutcome Outcome,
    string Details);

public sealed record WindowRescueBatchSummary(
    int Detected,
    int Rescued,
    int AccessDenied,
    int SkippedCooldown,
    int Failed,
    bool SilentGameMode);

/// <summary>Persisted under StoreSettings.WindowRescue; missing in v1.3.0 settings.json gracefully defaults.</summary>
public sealed class WindowRescueSettings
{
    public const string DefaultHotkey = "Ctrl+Alt+Shift+R";

    public bool Enabled { get; set; } = true;
    public bool AutoRescueOnDisplayOrWake { get; set; } = true;
    public bool RescueOnActivate { get; set; } = true;
    public bool EnableFlatBarRescue { get; set; } = true;
    public bool GameModeSilentProtection { get; set; } = true;
    public bool ExcludeOwnedWindows { get; set; } = true;
    public bool ShowRescueNotifications { get; set; } = true;
    /// <summary>Empty string means hotkey is removed/disabled.</summary>
    public string Hotkey { get; set; } = DefaultHotkey;
    public List<string> IgnoredProcesses { get; set; } = CreateDefaultIgnoredProcesses();
    public List<string> IgnoredClasses { get; set; } = CreateDefaultIgnoredClasses();
    public List<string> FlatBarProcesses { get; set; } = CreateDefaultFlatBarProcesses();

    public static List<string> CreateDefaultIgnoredProcesses() =>
    [
        "SAO Utils",
        "SAO Utils 2",
        "AnimaEngine",
        "LitePets",
        "PowerToys",
        "PowerToys.FancyZones",
        "PowerToys.Peek.UI",
        "Start10",
        "Start11",
        "StartAllBack",
        "TranslucentTB",
        "WallpaperEngine",
        "wallpaper32",
        "wallpaper64",
        "Rainmeter",
        "Everything"
    ];

    public static List<string> CreateDefaultIgnoredClasses() =>
    [
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "IME",
        "MSCTFIME UI",
        "Default IME",
        "CiceroUIWndFrame",
        "TaskListThumbnailWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "EdgeUiInputTopWndClass",
        "NativeHWNDHost"
    ];

    public static List<string> CreateDefaultFlatBarProcesses() =>
    [
        "chrome",
        "msedge",
        "brave",
        "vivaldi",
        "opera"
    ];

    public static string NormalizeProcessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4].Trim();
        return trimmed;
    }

    public void EnsureDefaultsIfNull()
    {
        Hotkey ??= "";
        IgnoredProcesses ??= CreateDefaultIgnoredProcesses();
        IgnoredClasses ??= CreateDefaultIgnoredClasses();
        FlatBarProcesses ??= CreateDefaultFlatBarProcesses();
    }

    public WindowRescueSettings Clone()
    {
        EnsureDefaultsIfNull();
        return new WindowRescueSettings
        {
            Enabled = Enabled,
            AutoRescueOnDisplayOrWake = AutoRescueOnDisplayOrWake,
            RescueOnActivate = RescueOnActivate,
            EnableFlatBarRescue = EnableFlatBarRescue,
            GameModeSilentProtection = GameModeSilentProtection,
            ExcludeOwnedWindows = ExcludeOwnedWindows,
            ShowRescueNotifications = ShowRescueNotifications,
            Hotkey = Hotkey,
            IgnoredProcesses = new List<string>(IgnoredProcesses),
            IgnoredClasses = new List<string>(IgnoredClasses),
            FlatBarProcesses = new List<string>(FlatBarProcesses)
        };
    }
}

/// <summary>Strict parser and canonical formatter for RegisterHotKey bindings.</summary>
public readonly record struct WindowHotkey(uint Modifiers, uint VirtualKey, string Normalized)
{
    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;
    public const uint ModNoRepeat = 0x4000;

    public static readonly WindowHotkey Empty = new(0, 0, "");

    public bool IsEmpty => Modifiers == 0 && VirtualKey == 0 && string.IsNullOrEmpty(Normalized);
    public uint RegistrationModifiers => IsEmpty ? 0u : Modifiers | ModNoRepeat;

    private static readonly Dictionary<string, (uint Vk, string Canonical)> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Up"] = (0x26, "Up"),
        ["Down"] = (0x28, "Down"),
        ["Left"] = (0x25, "Left"),
        ["Right"] = (0x27, "Right"),
        ["Home"] = (0x24, "Home"),
        ["End"] = (0x23, "End"),
        ["PageUp"] = (0x21, "PageUp"),
        ["PgUp"] = (0x21, "PageUp"),
        ["Prior"] = (0x21, "PageUp"),
        ["PageDown"] = (0x22, "PageDown"),
        ["PgDn"] = (0x22, "PageDown"),
        ["Next"] = (0x22, "PageDown"),
        ["Insert"] = (0x2D, "Insert"),
        ["Ins"] = (0x2D, "Insert"),
        ["Delete"] = (0x2E, "Delete"),
        ["Del"] = (0x2E, "Delete"),
        ["Backspace"] = (0x08, "Backspace"),
        ["Back"] = (0x08, "Backspace"),
        ["Tab"] = (0x09, "Tab"),
        ["Space"] = (0x20, "Space"),
        ["Enter"] = (0x0D, "Enter"),
        ["Return"] = (0x0D, "Enter"),
        ["Escape"] = (0x1B, "Escape"),
        ["Esc"] = (0x1B, "Escape"),
        ["Pause"] = (0x13, "Pause"),
        ["PrintScreen"] = (0x2C, "PrintScreen"),
        ["Snapshot"] = (0x2C, "PrintScreen")
    };

    private static readonly Dictionary<uint, string> VkToCanonical = BuildVkToCanonical();

    private static Dictionary<uint, string> BuildVkToCanonical()
    {
        var map = new Dictionary<uint, string>();
        for (uint c = 'A'; c <= 'Z'; c++) map[c] = ((char)c).ToString();
        for (uint d = '0'; d <= '9'; d++) map[d] = ((char)d).ToString();
        for (uint f = 1; f <= 24; f++) map[0x6Fu + f] = "F" + f.ToString(CultureInfo.InvariantCulture);
        foreach (var entry in NamedKeys.Values) map.TryAdd(entry.Vk, entry.Canonical);
        return map;
    }

    public static bool TryParse(string? input, out WindowHotkey hotkey, out string? error)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            hotkey = Empty;
            error = null;
            return true;
        }

        string trimmed = input.Trim();
        if (trimmed.Length > 64 || trimmed.Any(char.IsControl))
        {
            hotkey = Empty;
            error = "快捷键格式无效。";
            return false;
        }

        string[] parts = trimmed.Split('+');
        uint mods = 0;
        uint vk = 0;
        foreach (string rawPart in parts)
        {
            string part = rawPart.Trim();
            if (part.Length == 0)
            {
                hotkey = Empty;
                error = "快捷键包含空的按键片段。";
                return false;
            }
            if (TryParseModifier(part, out uint mod))
            {
                if ((mods & mod) != 0)
                {
                    hotkey = Empty;
                    error = $"快捷键包含重复修饰键“{part}”。";
                    return false;
                }
                mods |= mod;
                continue;
            }
            if (vk != 0)
            {
                hotkey = Empty;
                error = "快捷键只能包含一个主键。";
                return false;
            }
            if (!TryParsePrimaryKey(part, out vk))
            {
                hotkey = Empty;
                error = $"不支持的主键“{part}”。仅支持 A–Z、0–9、F1–F24 及方向/编辑/导航键。";
                return false;
            }
        }

        return ValidateAndBuild(mods, vk, out hotkey, out error);
    }

    public static bool TryFromWinFormsKey(Keys keyCode, bool ctrl, bool alt, bool shift, bool win, out WindowHotkey hotkey, out string? error)
    {
        uint mods = 0;
        if (ctrl) mods |= ModControl;
        if (alt) mods |= ModAlt;
        if (shift) mods |= ModShift;
        if (win) mods |= ModWin;

        Keys clean = keyCode & Keys.KeyCode;
        if (clean is Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
            or Keys.Menu or Keys.LMenu or Keys.RMenu
            or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
            or Keys.LWin or Keys.RWin or Keys.None)
        {
            hotkey = Empty;
            error = "请继续按下主键（如 A–Z、0–9、F1–F24）。";
            return false;
        }

        uint vk = (uint)clean;
        if (!VkToCanonical.ContainsKey(vk))
        {
            hotkey = Empty;
            error = $"不支持的按键“{clean}”。请使用 A–Z、0–9、F1–F24 或方向/编辑/导航键。";
            return false;
        }

        return ValidateAndBuild(mods, vk, out hotkey, out error);
    }

    public static string Format(uint modifiers, uint virtualKey)
    {
        if (modifiers == 0 && virtualKey == 0) return "";
        var tokens = new List<string>(5);
        if ((modifiers & ModControl) != 0) tokens.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) tokens.Add("Alt");
        if ((modifiers & ModShift) != 0) tokens.Add("Shift");
        if ((modifiers & ModWin) != 0) tokens.Add("Win");
        if (VkToCanonical.TryGetValue(virtualKey, out string? keyName)) tokens.Add(keyName);
        return string.Join("+", tokens);
    }

    private static bool ValidateAndBuild(uint mods, uint vk, out WindowHotkey hotkey, out string? error)
    {
        if (vk == 0)
        {
            hotkey = Empty;
            error = "快捷键缺少主键（如 R 或 F9）。";
            return false;
        }
        if (mods == 0)
        {
            hotkey = Empty;
            error = "快捷键必须包含修饰键（Ctrl / Alt / Shift / Win），不支持裸单键。";
            return false;
        }
        bool isF13ToF24 = vk is >= 0x7C and <= 0x87;
        if (mods == ModShift && !isF13ToF24)
        {
            hotkey = Empty;
            error = "不允许单独使用 Shift 作为修饰键（以免干扰正常大小写输入与文本编辑），请组合 Ctrl / Alt / Win。";
            return false;
        }
        bool isAlphaNumeric = vk is (>= (uint)'A' and <= (uint)'Z') or (>= (uint)'0' and <= (uint)'9');
        if (isAlphaNumeric && BitOperations.PopCount(mods) < 2)
        {
            string formatted = Format(mods, vk);
            hotkey = Empty;
            error = $"字母/数字快捷键“{formatted}”需至少包含两个修饰键（例如 Ctrl+Alt+R 或 Ctrl+Shift+R），避免劫持常用应用快捷键。";
            return false;
        }
        if (IsDangerousSystemHotkey(mods, vk))
        {
            string formatted = Format(mods, vk);
            hotkey = Empty;
            error = $"出于安全考虑，不允许绑定系统或常用编辑快捷键“{formatted}”。";
            return false;
        }
        hotkey = new WindowHotkey(mods, vk, Format(mods, vk));
        error = null;
        return true;
    }

    private static bool IsDangerousSystemHotkey(uint mods, uint vk) =>
        (mods == (ModControl | ModAlt) && vk == 0x2E)           // Ctrl+Alt+Delete
        || (mods == ModAlt && vk == 0x09)                       // Alt+Tab
        || (mods == (ModAlt | ModShift) && vk == 0x09)          // Alt+Shift+Tab
        || (mods == ModAlt && vk == 0x73)                       // Alt+F4
        || (mods == ModAlt && vk == 0x20)                       // Alt+Space
        || (mods == ModAlt && vk == 0x1B)                       // Alt+Esc
        || (mods == ModControl && vk == 0x1B)                   // Ctrl+Esc
        || (mods == (ModControl | ModShift) && vk == 0x1B)      // Ctrl+Shift+Esc
        || (mods == ModShift && vk is 0x2E or 0x2D)             // Shift+Delete / Shift+Insert
        || (mods == ModControl && vk == 0x2D)                   // Ctrl+Insert
        || (mods == ModControl && vk is (uint)'C' or (uint)'V' or (uint)'X' or (uint)'Z' or (uint)'S' or (uint)'A' or (uint)'F' or (uint)'W')
        || (mods == ModWin && vk == (uint)'L');                 // Win+L

    private static bool TryParseModifier(string token, out uint modifier)
    {
        switch (token.ToUpperInvariant())
        {
            case "CTRL":
            case "CONTROL":
                modifier = ModControl;
                return true;
            case "ALT":
            case "MENU":
                modifier = ModAlt;
                return true;
            case "SHIFT":
                modifier = ModShift;
                return true;
            case "WIN":
            case "WINDOWS":
            case "META":
            case "SUPER":
                modifier = ModWin;
                return true;
            default:
                modifier = 0;
                return false;
        }
    }

    private static bool TryParsePrimaryKey(string token, out uint vk)
    {
        if (token.Length == 1)
        {
            char upper = char.ToUpperInvariant(token[0]);
            if (upper is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                vk = upper;
                return true;
            }
        }
        if (token.Length == 2 && (token[0] is 'D' or 'd') && token[1] is >= '0' and <= '9')
        {
            vk = token[1];
            return true;
        }
        if (token.Length is 2 or 3 && (token[0] is 'F' or 'f')
            && int.TryParse(token.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fNum)
            && fNum is >= 1 and <= 24)
        {
            vk = (uint)(0x6F + fNum);
            return true;
        }
        if (NamedKeys.TryGetValue(token, out var named))
        {
            vk = named.Vk;
            return true;
        }
        vk = 0;
        return false;
    }
}

public enum DisplayPowerTransition
{
    None = 0,
    TurnedOff = 1,
    WokeUp = 2
}

/// <summary>Tracks Windows display power state transitions to distinguish Off vs Wake while ignoring initial sync and Dimmed.</summary>
internal sealed class PowerDisplayStateTracker
{
    public static readonly Guid GuidConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    public static readonly Guid GuidMonitorPowerOn = new("02731015-4510-4526-99e6-e5a17ebd1aea");

    private readonly Dictionary<Guid, int> lastStates = new();

    public DisplayPowerTransition EvaluateTransition(Guid powerSettingGuid, int newState)
    {
        if (powerSettingGuid != GuidConsoleDisplayState && powerSettingGuid != GuidMonitorPowerOn)
            return DisplayPowerTransition.None;
        if (!lastStates.TryGetValue(powerSettingGuid, out int previous))
        {
            // RegisterPowerSettingNotification immediately sends the current state; never trigger on startup.
            lastStates[powerSettingGuid] = newState;
            return DisplayPowerTransition.None;
        }
        lastStates[powerSettingGuid] = newState;
        if (previous != 0 && newState == 0)
            return DisplayPowerTransition.TurnedOff;
        if (previous == 0 && newState == 1)
            return DisplayPowerTransition.WokeUp;
        return DisplayPowerTransition.None;
    }

    public bool ShouldTriggerDisplayWake(Guid powerSettingGuid, int newState) =>
        EvaluateTransition(powerSettingGuid, newState) == DisplayPowerTransition.WokeUp;

    public void Reset() => lastStates.Clear();
}

/// <summary>100% pure-function anomaly classifier and safe rescue geometry engine.</summary>
public static class WindowRescueEvaluator
{
    public const long WsCaption = 0x00C00000L;
    public const long WsThickFrame = 0x00040000L;
    public const long WsChild = 0x40000000L;
    public const long WsExTopmost = 0x00000008L;
    public const long WsExToolWindow = 0x00000080L;
    public const long WsExNoActivate = 0x08000000L;
    public const int SwHide = 0;
    public const int SwShowNormal = 1;
    public const int SwShowMinimized = 2;
    public const int SwShowMaximized = 3;
    public const int SwShowNoActivate = 4;
    public const int SwShowMinNoActive = 7;

    private static readonly HashSet<string> BuiltInProtectedClasses = new(WindowRescueSettings.CreateDefaultIgnoredClasses(), StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> BuiltInHardExcludedClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ghost",
        "Windows.UI.Core.CoreWindow",
        "ApplicationFrameInputSinkWindow",
        "Xaml_WindowedPopupClass",
        "ForegroundStaging",
        "Shell_InputSwitchTopLevelWindow",
        "MultitaskingViewFrame"
    };

    private static readonly HashSet<string> BuiltInHardExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "SearchHost",
        "SearchApp",
        "LockApp",
        "TextInputHost"
    };

    public static bool IsBuiltInProtectedClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        string trimmed = className.Trim();
        return BuiltInProtectedClasses.Contains(trimmed) || BuiltInHardExcludedClasses.Contains(trimmed);
    }

    public static bool IsBuiltInProtectedProcess(string? processName)
    {
        string norm = WindowRescueSettings.NormalizeProcessName(processName);
        return norm.Length > 0 && BuiltInHardExcludedProcesses.Contains(norm);
    }

    public static bool IsFullscreenBounds(WinRect rect, IReadOnlyList<MonitorState> monitors)
    {
        if (rect.IsEmpty || monitors.Count == 0) return false;
        foreach (MonitorState monitor in monitors)
        {
            if (Math.Abs(rect.Left - monitor.X) <= 2
                && Math.Abs(rect.Top - monitor.Y) <= 2
                && Math.Abs(rect.Right - (monitor.X + monitor.Width)) <= 2
                && Math.Abs(rect.Bottom - (monitor.Y + monitor.Height)) <= 2)
                return true;
        }
        return false;
    }

    public static bool IsCacheQualityRect(WinRect rect, IReadOnlyList<MonitorState> monitors)
    {
        if (rect.Width < 320 || rect.Height < 200 || monitors.Count == 0) return false;
        var workAreas = monitors.Select(m => WinRect.FromRectangle(m.GetEffectiveWorkArea())).ToList();
        return FindCoveringWorkArea(rect, workAreas, minCoveragePercent: 80) is not null;
    }

    public static bool IsEligibleWindow(
        WindowInspectInfo window,
        WindowRescueSettings settings,
        IReadOnlyList<MonitorState> monitors,
        out string? exclusionReason)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);
        settings.EnsureDefaultsIfNull();

        if (!window.IsVisible) { exclusionReason = "不可见窗口"; return false; }
        if (window.IsChild || ((long)window.Style & WsChild) != 0) { exclusionReason = "子窗口"; return false; }
        if (window.IsOwnProcess) { exclusionReason = "本程序窗口"; return false; }
        if (window.IsIconic || window.ShowCmd == SwShowMinimized) { exclusionReason = "已最小化"; return false; }
        if (window.ShowCmd == SwHide) { exclusionReason = "隐藏状态"; return false; }
        if (window.IsCloaked) { exclusionReason = "系统/虚拟桌面隐藏 (Cloaked)"; return false; }
        if (((long)window.ExStyle & WsExToolWindow) != 0) { exclusionReason = "工具浮窗 (ToolWindow)"; return false; }
        if (((long)window.ExStyle & WsExNoActivate) != 0) { exclusionReason = "无激活浮窗 (NoActivate)"; return false; }
        if (settings.ExcludeOwnedWindows && window.HasOwner) { exclusionReason = "附属弹窗 (Owned)"; return false; }
        if (IsBuiltInProtectedClass(window.ClassName)) { exclusionReason = "系统壳层 / 输入法窗口"; return false; }
        if (IsBuiltInProtectedProcess(window.ProcessName)) { exclusionReason = "系统壳层宿主进程"; return false; }

        string normProcess = WindowRescueSettings.NormalizeProcessName(window.ProcessName);
        if (normProcess.Length > 0 && settings.IgnoredProcesses.Any(p =>
            StringComparer.OrdinalIgnoreCase.Equals(WindowRescueSettings.NormalizeProcessName(p), normProcess)))
        {
            exclusionReason = $"忽略进程（{normProcess}）";
            return false;
        }

        string trimmedClass = window.ClassName?.Trim() ?? "";
        if (trimmedClass.Length > 0 && settings.IgnoredClasses.Any(c =>
            StringComparer.OrdinalIgnoreCase.Equals(c?.Trim(), trimmedClass)))
        {
            exclusionReason = $"忽略类名（{trimmedClass}）";
            return false;
        }

        if (window.WindowRect.Width <= 0 || window.WindowRect.Height <= 0)
        {
            exclusionReason = "零尺寸辅助窗";
            return false;
        }

        if (IsFullscreenBounds(window.WindowRect, monitors))
        {
            exclusionReason = "全屏 / 无边框全屏窗口";
            return false;
        }

        exclusionReason = null;
        return true;
    }

    public static WindowAnomalyKind EvaluateAnomaly(
        WindowInspectInfo window,
        WindowRescueSettings settings,
        IReadOnlyList<MonitorState> monitors,
        out string reason)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(monitors);
        settings.EnsureDefaultsIfNull();

        if (monitors.Count == 0)
        {
            reason = "未检测到活动显示器";
            return WindowAnomalyKind.None;
        }

        if (!IsEligibleWindow(window, settings, monitors, out string? exclusion))
        {
            reason = exclusion ?? "已排除";
            return WindowAnomalyKind.None;
        }

        var monitorBounds = new List<WinRect>(monitors.Count);
        var workAreas = new List<WinRect>(monitors.Count);
        foreach (MonitorState monitor in monitors)
        {
            monitorBounds.Add(new WinRect(monitor.X, monitor.Y, monitor.X + monitor.Width, monitor.Y + monitor.Height));
            workAreas.Add(WinRect.FromRectangle(monitor.GetEffectiveWorkArea()));
        }

        long physicalVisibleArea = 0;
        bool hasAnyPhysicalIntersection = false;
        foreach (WinRect bounds in monitorBounds)
        {
            WinRect inter = WinRect.Intersect(window.WindowRect, bounds);
            if (!inter.IsEmpty)
            {
                hasAnyPhysicalIntersection = true;
                physicalVisibleArea += inter.Area;
            }
        }
        physicalVisibleArea = Math.Min(physicalVisibleArea, window.WindowRect.Area);

        bool hasAnyWorkIntersection = false;
        int maxVisibleWidth = 0;
        int maxVisibleHeight = 0;
        bool zoomedClearlyVisible = false;

        foreach (WinRect work in workAreas)
        {
            WinRect inter = WinRect.Intersect(window.WindowRect, work);
            if (!inter.IsEmpty)
            {
                hasAnyWorkIntersection = true;
                if (inter.Width > maxVisibleWidth) maxVisibleWidth = inter.Width;
                if (inter.Height > maxVisibleHeight) maxVisibleHeight = inter.Height;
                if (window.IsZoomed && inter.Width >= 200 && inter.Height >= 100)
                    zoomedClearlyVisible = true;
            }
        }

        // A. -32000 coordinate deadlock (zero intersection with all physical monitors and work areas).
        bool hasDeadlockCoord = window.WindowRect.Left <= -10000
            || window.WindowRect.Top <= -10000
            || window.NormalRect.Left <= -10000
            || window.NormalRect.Top <= -10000;
        if (hasDeadlockCoord && !hasAnyPhysicalIntersection && !hasAnyWorkIntersection)
        {
            reason = $"坐标死锁（当前 {window.WindowRect.FormatCompact()}，Normal {window.NormalRect.FormatCompact()}）";
            return WindowAnomalyKind.DeadlockMinus32000;
        }

        // Protect maximized windows with -8px DWM invisible borders.
        if (zoomedClearlyVisible)
        {
            reason = "正常（最大化窗口）";
            return WindowAnomalyKind.None;
        }

        // B. Offscreen or ungrabbable outside active monitors.
        // Any window with >= 90% of its area inside active physical monitor bounds (including small 36px dock bars,
        // 30x30 floating balls, or taskbar-docked lyric bars) is strictly protected from Offscreen classification.
        bool mostlyInsidePhysicalMonitors = window.WindowRect.Area > 0
            && physicalVisibleArea * 100L >= window.WindowRect.Area * 90L;

        if (!mostlyInsidePhysicalMonitors)
        {
            if (!hasAnyPhysicalIntersection && !hasAnyWorkIntersection)
            {
                reason = $"完全位于所有活动屏幕之外（{window.WindowRect.FormatCompact()}）";
                return WindowAnomalyKind.OffscreenNoVisibleArea;
            }

            var grabBand = new WinRect(
                window.WindowRect.Left,
                window.WindowRect.Top,
                window.WindowRect.Right,
                Math.Min(window.WindowRect.Bottom, window.WindowRect.Top + 48));
            bool hasGrabbableTitle = false;
            foreach (WinRect work in workAreas)
            {
                WinRect grabInter = WinRect.Intersect(grabBand, work);
                if (grabInter.Width >= 40 && grabInter.Height >= 12)
                {
                    hasGrabbableTitle = true;
                    break;
                }
            }

            if (maxVisibleWidth < 40 || maxVisibleHeight < 32 || !hasGrabbableTitle)
            {
                reason = !hasGrabbableTitle
                    ? $"窗口标题栏已越出活动屏幕顶边无法拖回（屏内仅见 {maxVisibleWidth}×{maxVisibleHeight}px）"
                    : $"屏内仅残留 {maxVisibleWidth}×{maxVisibleHeight}px 且无法拖回";
                return WindowAnomalyKind.OffscreenNoVisibleArea;
            }
        }

        // C. Chromium/Electron browser collapsed into an unusable horizontal flat bar.
        // Excludes WS_EX_TOPMOST (Picture-in-Picture / always-on-top mini players) and untitled Chromium helper frames.
        if (settings.EnableFlatBarRescue
            && !window.IsZoomed
            && !window.HasOwner
            && ((long)window.ExStyle & WsExTopmost) == 0
            && !string.IsNullOrWhiteSpace(window.Title)
            && StringComparer.OrdinalIgnoreCase.Equals(window.ClassName?.Trim(), "Chrome_WidgetWin_1")
            && IsFlatBarProcess(window.ProcessName, settings)
            && ((long)window.Style & WsThickFrame) != 0
            && window.WindowRect.Width >= 360
            && window.WindowRect.Height is >= 24 and < 180)
        {
            reason = $"浏览器主窗口高度异常塌陷为扁条（{window.WindowRect.Width}×{window.WindowRect.Height}px）";
            return WindowAnomalyKind.FlatBarCollapsed;
        }

        reason = "正常可见";
        return WindowAnomalyKind.None;
    }

    public static WindowEvaluation Evaluate(
        WindowInspectInfo window,
        WindowRescueSettings settings,
        IReadOnlyList<MonitorState> monitors,
        WinRect? cachedValidRect = null)
    {
        bool eligible = IsEligibleWindow(window, settings, monitors, out string? exclusion);
        if (!eligible)
            return new WindowEvaluation(window, false, exclusion, WindowAnomalyKind.None, exclusion ?? "已排除", null);

        WindowAnomalyKind anomaly = EvaluateAnomaly(window, settings, monitors, out string reason);
        WinRect? suggested = anomaly == WindowAnomalyKind.None || monitors.Count == 0
            ? null
            : ComputeRescueTarget(window, anomaly, cachedValidRect, monitors);
        return new WindowEvaluation(window, true, null, anomaly, reason, suggested);
    }

    public static WinRect ComputeRescueTarget(
        WindowInspectInfo window,
        WindowAnomalyKind anomaly,
        WinRect? cachedValidRect,
        IReadOnlyList<MonitorState> monitors)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(monitors);
        if (monitors.Count == 0)
            throw new InvalidOperationException("未检测到活动显示器，无法计算召回目标位置。");

        MonitorState primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        WinRect primaryWork = WinRect.FromRectangle(primary.GetEffectiveWorkArea());
        var workAreas = monitors.Select(m => WinRect.FromRectangle(m.GetEffectiveWorkArea())).ToList();

        if (anomaly == WindowAnomalyKind.FlatBarCollapsed)
            return ComputeFlatBarTarget(window, cachedValidRect, primaryWork, workAreas);

        // 1. Prefer cached valid rectangle if at least 80% of its area still falls inside a currently active monitor work area.
        if (cachedValidRect is { } cached && !cached.IsEmpty)
        {
            WinRect? hostWork = FindCoveringWorkArea(cached, workAreas, minCoveragePercent: 80);
            if (hostWork is { } work)
                return ClampToWorkArea(cached, work);
        }

        // 2. If no live cache hit and NormalRect holds a non-deadlocked reasonable rectangle (e.g. 160x28 -32000 stub
        // whose rcNormalPosition still records the true 1120x760 window), prefer it when >= 80% in an active monitor.
        bool hasUsableNormalRect = window.NormalRect.Left > -10000
            && window.NormalRect.Top > -10000
            && window.NormalRect.Width >= 320
            && window.NormalRect.Height >= 240;
        if (hasUsableNormalRect
            && FindCoveringWorkArea(window.NormalRect, workAreas, minCoveragePercent: 80) is { } normalHostWork)
        {
            return ClampToWorkArea(window.NormalRect, normalHostWork);
        }

        int maxW = Math.Max(1, (int)Math.Round(primaryWork.Width * 0.85));
        int maxH = Math.Max(1, (int)Math.Round(primaryWork.Height * 0.85));
        int srcW = window.WindowRect.Width;
        int srcH = window.WindowRect.Height;

        if ((srcW < 480 || srcH < 360) && hasUsableNormalRect)
        {
            srcW = window.NormalRect.Width;
            srcH = window.NormalRect.Height;
        }

        bool isFixedSizeDialog = ((long)window.Style & WsThickFrame) == 0;
        int targetW;
        int targetH;
        if (isFixedSizeDialog && srcW >= 120 && srcH >= 80 && srcW <= maxW && srcH <= maxH)
        {
            // Keep fixed-size dialogs at their exact native size; only relocate them into view.
            targetW = srcW;
            targetH = srcH;
        }
        else
        {
            targetW = srcW < 480 ? Math.Min(680, maxW) : Math.Min(srcW, maxW);
            targetH = srcH < 360 ? Math.Min(500, maxH) : Math.Min(srcH, maxH);
        }
        targetW = Math.Max(1, Math.Min(targetW, primaryWork.Width));
        targetH = Math.Max(1, Math.Min(targetH, primaryWork.Height));

        int left = primaryWork.Left + (primaryWork.Width - targetW) / 2;
        int top = primaryWork.Top + (primaryWork.Height - targetH) / 2;
        return new WinRect(left, top, left + targetW, top + targetH);
    }

    private static WinRect ComputeFlatBarTarget(
        WindowInspectInfo window,
        WinRect? cachedValidRect,
        WinRect primaryWork,
        List<WinRect> workAreas)
    {
        WinRect bestWork = primaryWork;
        long bestOverlap = 0;
        foreach (WinRect work in workAreas)
        {
            long area = WinRect.Intersect(window.WindowRect, work).Area;
            if (area > bestOverlap)
            {
                bestOverlap = area;
                bestWork = work;
            }
        }

        int maxH = Math.Max(1, (int)Math.Round(bestWork.Height * 0.85));
        int minH = Math.Min(560, maxH);
        int targetH = cachedValidRect is { } cached && cached.Height >= 360
            ? Math.Clamp(cached.Height, minH, maxH)
            : Math.Clamp((int)Math.Round(bestWork.Height * 0.72), minH, maxH);

        bool inPlace = bestOverlap > 0
            && window.WindowRect.Left >= bestWork.Left - 40
            && window.WindowRect.Right <= bestWork.Right + 40
            && window.WindowRect.Top >= bestWork.Top - 20
            && window.WindowRect.Top < bestWork.Bottom - 80;

        if (inPlace)
        {
            int width = Math.Clamp(window.WindowRect.Width, Math.Min(360, bestWork.Width), bestWork.Width);
            var desired = new WinRect(window.WindowRect.Left, window.WindowRect.Top, window.WindowRect.Left + width, window.WindowRect.Top + targetH);
            return ClampToWorkArea(desired, bestWork);
        }

        if (cachedValidRect is { } cachedPos && !cachedPos.IsEmpty
            && FindCoveringWorkArea(cachedPos, workAreas, minCoveragePercent: 80) is { } cachedWork)
        {
            int cachedMaxH = Math.Max(1, (int)Math.Round(cachedWork.Height * 0.85));
            int cachedMinH = Math.Min(560, cachedMaxH);
            int h = Math.Clamp(cachedPos.Height, cachedMinH, cachedMaxH);
            var desired = new WinRect(cachedPos.Left, cachedPos.Top, cachedPos.Left + cachedPos.Width, cachedPos.Top + h);
            return ClampToWorkArea(desired, cachedWork);
        }

        int fallbackMaxW = Math.Max(1, (int)Math.Round(primaryWork.Width * 0.85));
        int fallbackMaxH = Math.Max(1, (int)Math.Round(primaryWork.Height * 0.85));
        int fallbackMinH = Math.Min(560, fallbackMaxH);
        int fallbackW = Math.Clamp(window.WindowRect.Width, Math.Min(680, fallbackMaxW), fallbackMaxW);
        int fallbackH = Math.Clamp((int)Math.Round(primaryWork.Height * 0.72), fallbackMinH, fallbackMaxH);
        int left = primaryWork.Left + (primaryWork.Width - fallbackW) / 2;
        int top = primaryWork.Top + (primaryWork.Height - fallbackH) / 2;
        return new WinRect(left, top, left + fallbackW, top + fallbackH);
    }

    /// <summary>Finds the monitor governing WINDOWPLACEMENT workspace offset (MONITOR_DEFAULTTOPRIMARY semantics).</summary>
    public static MonitorState FindPlacementMonitor(WinRect rect, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0)
            throw new InvalidOperationException("未检测到活动显示器。");
        MonitorState primary = monitors.FirstOrDefault(m => m.Primary) ?? monitors[0];
        if (rect.IsEmpty) return primary;

        MonitorState? best = null;
        long bestArea = 0;
        foreach (MonitorState monitor in monitors)
        {
            var bounds = new WinRect(monitor.X, monitor.Y, monitor.X + monitor.Width, monitor.Y + monitor.Height);
            long area = WinRect.Intersect(rect, bounds).Area;
            if (area > bestArea)
            {
                bestArea = area;
                best = monitor;
            }
        }
        return best ?? primary;
    }

    public static (int OffsetX, int OffsetY) GetMonitorWorkAreaOffset(MonitorState monitor)
    {
        Rectangle work = monitor.GetEffectiveWorkArea();
        return (work.Left - monitor.X, work.Top - monitor.Y);
    }

    /// <summary>Converts screen coordinates into WINDOWPLACEMENT workspace coordinates using the target monitor's own taskbar offset.</summary>
    public static WinRect ToWorkspaceRect(WinRect screenRect, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0) return screenRect;
        MonitorState owner = FindPlacementMonitor(screenRect, monitors);
        var (ox, oy) = GetMonitorWorkAreaOffset(owner);
        return new WinRect(screenRect.Left - ox, screenRect.Top - oy, screenRect.Right - ox, screenRect.Bottom - oy);
    }

    /// <summary>Converts WINDOWPLACEMENT workspace coordinates back into screen coordinates using the governing monitor's taskbar offset.</summary>
    public static WinRect FromWorkspaceRect(WinRect workspaceRect, IReadOnlyList<MonitorState> monitors)
    {
        if (monitors.Count == 0) return workspaceRect;
        MonitorState owner = FindPlacementMonitor(workspaceRect, monitors);
        var (ox, oy) = GetMonitorWorkAreaOffset(owner);
        return new WinRect(workspaceRect.Left + ox, workspaceRect.Top + oy, workspaceRect.Right + ox, workspaceRect.Bottom + oy);
    }

    /// <summary>Converts screen coordinates into WINDOWPLACEMENT workspace coordinates relative to a primary work area.</summary>
    public static WinRect ToWorkspaceRect(WinRect screenRect, WinRect primaryWorkArea) =>
        new(screenRect.Left - primaryWorkArea.Left,
            screenRect.Top - primaryWorkArea.Top,
            screenRect.Right - primaryWorkArea.Left,
            screenRect.Bottom - primaryWorkArea.Top);

    /// <summary>Converts WINDOWPLACEMENT workspace coordinates back into screen coordinates relative to a primary work area.</summary>
    public static WinRect FromWorkspaceRect(WinRect workspaceRect, WinRect primaryWorkArea) =>
        new(workspaceRect.Left + primaryWorkArea.Left,
            workspaceRect.Top + primaryWorkArea.Top,
            workspaceRect.Right + primaryWorkArea.Left,
            workspaceRect.Bottom + primaryWorkArea.Top);

    public static bool IsFlatBarProcess(string? processName, WindowRescueSettings settings)
    {
        string norm = WindowRescueSettings.NormalizeProcessName(processName);
        if (norm.Length == 0) return false;
        return settings.FlatBarProcesses.Any(p =>
            StringComparer.OrdinalIgnoreCase.Equals(WindowRescueSettings.NormalizeProcessName(p), norm));
    }

    public static string AnomalyDisplayName(WindowAnomalyKind kind) => kind switch
    {
        WindowAnomalyKind.DeadlockMinus32000 => "-32000 隐形死锁",
        WindowAnomalyKind.OffscreenNoVisibleArea => "屏外失踪",
        WindowAnomalyKind.FlatBarCollapsed => "浏览器扁条塌陷",
        WindowAnomalyKind.PositionDrifted => "窗口位置漂移",
        _ => "正常"
    };

    public static string OutcomeDisplayName(WindowRescueOutcome outcome) => outcome switch
    {
        WindowRescueOutcome.Rescued => "已召回",
        WindowRescueOutcome.SkippedNormal => "正常（未移动）",
        WindowRescueOutcome.SkippedExcluded => "已排除",
        WindowRescueOutcome.SkippedCooldown => "冷却中跳过",
        WindowRescueOutcome.AccessDeniedUipi => "管理员窗口受限 (UIPI)",
        WindowRescueOutcome.WindowClosed => "窗口已关闭",
        WindowRescueOutcome.VerificationFailed => "回读校验未通过",
        WindowRescueOutcome.HungWindow => "目标窗口无响应",
        WindowRescueOutcome.SkippedGameMode => "游戏全屏静默跳过",
        _ => "失败"
    };

    private static WinRect? FindCoveringWorkArea(WinRect candidate, List<WinRect> workAreas, int minCoveragePercent)
    {
        WinRect? best = null;
        long bestArea = 0;
        long required = candidate.Area * minCoveragePercent;
        foreach (WinRect work in workAreas)
        {
            long interArea = WinRect.Intersect(candidate, work).Area;
            if (interArea * 100L >= required && interArea > bestArea)
            {
                bestArea = interArea;
                best = work;
            }
        }
        return best;
    }

    private static WinRect ClampToWorkArea(WinRect rect, WinRect work)
    {
        int w = Math.Max(1, Math.Min(rect.Width, work.Width));
        int h = Math.Max(1, Math.Min(rect.Height, work.Height));
        int left = Math.Clamp(rect.Left, work.Left, work.Right - w);
        int top = Math.Clamp(rect.Top, work.Top, work.Bottom - h);
        return new WinRect(left, top, left + w, top + h);
    }
}
