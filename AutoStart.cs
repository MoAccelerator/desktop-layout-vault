using Microsoft.Win32;

namespace DesktopLayoutVault;

/// <summary>Current-user logon startup only; never installs files or changes other startup entries.</summary>
public static class AutoStart
{
    public const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RegistryValueName = "DesktopLayoutVault";

    public static string InstalledExecutablePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "DesktopLayoutVault", "DesktopLayoutVault.exe");

    public static bool IsRunningFromInstalledPath =>
        !string.IsNullOrWhiteSpace(Environment.ProcessPath)
        && string.Equals(Path.GetFullPath(Environment.ProcessPath), Path.GetFullPath(InstalledExecutablePath), StringComparison.OrdinalIgnoreCase);

    public static string BuildCommand(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)
            || executablePath.Any(character => char.IsControl(character) || character == '"')
            || !Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("开机启动程序必须使用不含引号或控制字符的完整路径。", nameof(executablePath));

        string fullPath = Path.GetFullPath(executablePath);
        if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("开机启动目标必须是 Windows 可执行程序。", nameof(executablePath));

        return "\"" + fullPath + "\" --startup";
    }

    public static bool IsRegisteredFor(string executablePath, string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        return string.Equals(BuildCommand(executablePath), command.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static string? GetRegisteredCommand()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
        return key?.GetValue(RegistryValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    public static bool IsEnabled() => IsRegisteredFor(InstalledExecutablePath, GetRegisteredCommand());

    public static void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            string executable = InstalledExecutablePath;
            if (!File.Exists(executable))
                throw new InvalidOperationException("尚未安装到稳定的用户程序目录，无法启用开机自启。请先把程序安装到：" + executable);

            string command = BuildCommand(executable);
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true)
                ?? throw new IOException("无法打开当前用户的开机启动项。");
            key.SetValue(RegistryValueName, command, RegistryValueKind.String);
            key.Flush();
            if (key.GetValue(RegistryValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string actual
                || !IsRegisteredFor(executable, actual))
                throw new IOException("开机启动项写入后未通过核对。");
        }
        else
        {
            // No key creation and no changes to any other application's startup entry.
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
            key?.DeleteValue(RegistryValueName, throwOnMissingValue: false);
            key?.Flush();
        }
    }
}
