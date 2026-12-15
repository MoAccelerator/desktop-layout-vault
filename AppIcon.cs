using System.Reflection;

namespace DesktopLayoutVault;

internal static class AppIcon
{
    // Keep the shared icons alive while Windows may paint a form or notification icon.
    /// <summary>32×32 window/taskbar icon.</summary>
    public static Icon Shared { get; } = Load(new Size(32, 32));

    /// <summary>Notification-area icon decoded at the system small-icon size (16×16 at 100%), so it stays sharp instead of being downscaled.</summary>
    public static Icon Tray { get; } = Load(TraySize());

    private static Size TraySize()
    {
        var size = SystemInformation.SmallIconSize;
        return size.Width > 0 && size.Height > 0 ? size : new Size(16, 16);
    }

    private static Icon Load(Size size)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopLayoutVault.AppIcon.ico")
            ?? throw new InvalidOperationException("程序图标资源缺失。");
        using var source = new Icon(stream, size);
        return (Icon)source.Clone();
    }
}
