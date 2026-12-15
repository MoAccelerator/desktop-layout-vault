using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopLayoutVault;

/// <summary>Preserves opaque Explorer caches. Never writes registry values or refreshes Explorer.</summary>
public static class RegistryArchive
{
    private static readonly (string Name, string Path)[] Sources =
    [
        ("shell-desktop", @"Software\Microsoft\Windows\Shell\Bags\1\Desktop"),
        ("shellnoroam-desktop", @"Software\Microsoft\Windows\ShellNoRoam\Bags\1\Desktop"),
        ("classes-desktop", @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\1\Desktop"),
        ("explorer-desktop-streams", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Streams\Desktop"),
        ("desktop-windowmetrics", @"Control Panel\Desktop\WindowMetrics"),
        ("desktop-permonitor-settings", @"Control Panel\Desktop\PerMonitorSettings")
    ];

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();

    public static string EnsureInitialArchive(string rootPath)
    {
        lock (Gate)
        {
            var parent = Path.Combine(Path.GetFullPath(rootPath), "registry-archives");
            Directory.CreateDirectory(parent);
            var existing = Directory.EnumerateDirectories(parent, "initial-*")
                .Where(x => File.Exists(Path.Combine(x, "manifest.json")))
                .OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
            return existing ?? CreateCore(rootPath, "initial");
        }
    }

    public static string Create(string rootPath)
    {
        lock (Gate) return CreateCore(rootPath, "manual");
    }

    private static string CreateCore(string rootPath, string prefix)
    {
        var parent = Path.Combine(Path.GetFullPath(rootPath), "registry-archives");
        Directory.CreateDirectory(parent);
        var suffix = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N")[..8];
        var destination = Path.Combine(parent, prefix + "-" + suffix);
        var pending = Path.Combine(parent, ".pending-" + suffix);
        Directory.CreateDirectory(pending);
        bool moved = false;
        try
        {
            var keys = new List<KeyArchive>();
            var warnings = new List<string>();
            foreach (var source in Sources)
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(source.Path, false);
                    if (key is null)
                    {
                        keys.Add(new("HKEY_CURRENT_USER\\" + source.Path, false, [], []));
                        continue;
                    }
                    keys.Add(ReadKey(key, "HKEY_CURRENT_USER\\" + source.Path, warnings));
                    var exportPath = Path.Combine(pending, source.Name + ".reg");
                    Export(source.Path, exportPath, warnings);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                    warnings.Add($"Registry key could not be read (HKEY_CURRENT_USER\\{source.Path}): {ex.Message}");
                    keys.Add(new("HKEY_CURRENT_USER\\" + source.Path, false, [], []));
                }
            }
            foreach (var key in keys)
            {
                foreach (var value in key.Values.Where(v => v.Base64 is not null))
                {
                    // A separate original byte-for-byte IconLayouts copy makes later investigation possible.
                    if (string.Equals(value.Name, "IconLayouts", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(key.Path, @"HKEY_CURRENT_USER\Software\Microsoft\Windows\Shell\Bags\1\Desktop", StringComparison.OrdinalIgnoreCase))
                        File.WriteAllBytes(Path.Combine(pending, "IconLayouts.bin"), Convert.FromBase64String(value.Base64!));
                }
            }
            var manifest = new
            {
                Version = 1,
                CapturedUtc = DateTimeOffset.UtcNow,
                Machine = Environment.MachineName,
                WindowsVersion = Environment.OSVersion.VersionString,
                ProcessBitness = Environment.Is64BitProcess ? 64 : 32,
                Scope = "Raw registry cache preservation only. This is not a reconstructed or verified historical desktop layout. Reads are not an atomic registry snapshot.",
                Registry = keys,
                Warnings = warnings,
                Files = Directory.EnumerateFiles(pending).Select(file => new
                {
                    Name = Path.GetFileName(file),
                    Bytes = new FileInfo(file).Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))
                }).ToArray()
            };
            File.WriteAllText(Path.Combine(pending, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(pending, "说明.txt"),
                "这是 Windows 桌面相关注册表缓存的只读备份。\r\n" +
                "IconLayouts 是未解码的原始二进制；本备份不能证明切换屏幕前的双屏布局仍然存在。\r\n" +
                "manifest.json 包含值类型、原始二进制 Base64、字符串和数值；.reg 文件是额外的原生导出。\r\n" +
                "软件不会自动导入注册表或重启资源管理器。恢复图标请使用软件中已保存并可验证的布局快照。\r\n",
                new UTF8Encoding(false));
            Directory.Move(pending, destination);
            moved = true;
            return destination;
        }
        finally
        {
            if (!moved && Directory.Exists(pending))
            {
                try { Directory.Delete(pending, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static KeyArchive ReadKey(RegistryKey key, string path, List<string> warnings)
    {
        var values = new List<ValueArchive>();
        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is byte[] bytes)
                values.Add(new(name, kind.ToString(), null, Convert.ToBase64String(bytes), bytes.Length,
                    Convert.ToHexString(SHA256.HashData(bytes))));
            else
                values.Add(new(name, kind.ToString(), value, null, null, null));
        }
        var children = new List<KeyArchive>();
        foreach (var name in key.GetSubKeyNames())
        {
            try
            {
                using var child = key.OpenSubKey(name, false);
                if (child is null)
                {
                    warnings.Add("Registry key disappeared while being preserved: " + path + "\\" + name);
                    continue;
                }
                children.Add(ReadKey(child, path + "\\" + name, warnings));
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                warnings.Add($"Registry subkey could not be read ({path}\\{name}): {ex.Message}");
            }
        }
        return new(path, true, values, children);
    }

    private static void Export(string path, string file, List<string> warnings)
    {
        bool succeeded = false;
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "reg.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("export");
            start.ArgumentList.Add("HKEY_CURRENT_USER\\" + path);
            start.ArgumentList.Add(file);
            start.ArgumentList.Add("/y");
            using var process = Process.Start(start) ?? throw new IOException("Could not start reg.exe.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                process.WaitForExit();
                warnings.Add("Native .reg export timed out for " + path + "; JSON values were preserved.");
            }
            else if (process.ExitCode != 0)
            {
                warnings.Add("Native .reg export failed for " + path + "; JSON values were preserved. " + error.GetAwaiter().GetResult());
            }
            else
            {
                succeeded = true;
            }
            output.GetAwaiter().GetResult();
            error.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            warnings.Add("Native .reg export unavailable for " + path + "; JSON values were preserved. " + ex.Message);
        }
        finally
        {
            if (!succeeded && File.Exists(file))
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private sealed record KeyArchive(string Path, bool Present, List<ValueArchive> Values, List<KeyArchive> Subkeys);
    private sealed record ValueArchive(string Name, string Kind, object? Value, string? Base64, int? Bytes, string? Sha256);
}
