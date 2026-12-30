using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DesktopLayoutVault;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        // Offline requests take precedence even if a conflicting live command was supplied.
        if (HasArg(args, "--self-test"))
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            return Verification.Run();
        }
        string[] previews = ["--render-preview", "--render-rescue-preview", "--render-drift-preview",
            "--render-collection-preview", "--render-history-preview", "--render-tray-menu-preview", "--render-dialog-preview"];
        foreach (var flag in previews)
        {
            int index = IndexOfArg(args, flag);
            if (index < 0) continue;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            return index + 1 < args.Length ? RenderPreview(args, flag, Path.GetFullPath(args[index + 1])) : 1;
        }
        bool startup = HasArg(args, "--startup");
        if (HasArg(args, "--exit-running"))
        {
            return ExitRunningInstance();
        }
        if (HasArg(args, "--enable-autostart") || HasArg(args, "--disable-autostart"))
        {
            try
            {
                AutoStart.SetEnabled(HasArg(args, "--enable-autostart"));
                return 0;
            }
            catch (Exception ex)
            {
                TryWriteStoreError("autostart-error.txt", ex.ToString());
                return 1;
            }
        }
        if (HasArg(args, "--diagnose") || HasArg(args, "--verify-restore"))
        {
            try
            {
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                bool preflightOnly = HasArg(args, "--verify-restore") && !HasArg(args, "--diagnose");
                string? archive = preflightOnly ? null : RegistryArchive.EnsureInitialArchive(store.RootPath);
                var snapshot = NativeDesktop.Capture();
                SavedLayout? saved = preflightOnly ? null : store.Save("首次保护 · 当前桌面", snapshot, "initial");
                var verification = HasArg(args, "--verify-restore") ? NativeDesktop.Restore(snapshot, verifyOnly: true) : null;
                var report = new
                {
                    Success = true,
                    snapshot.Icons.Count,
                    Monitors = snapshot.Monitors,
                    snapshot.IconSize,
                    snapshot.FolderFlags,
                    GridSpacing = new { X = snapshot.GridSpacingX, Y = snapshot.GridSpacingY },
                    Archive = archive,
                    SnapshotId = saved?.Id,
                    DataPath = store.RootPath,
                    CapturedAt = DateTimeOffset.Now,
                    RestorePreflight = verification,
                    DesktopMoved = false,
                    DataStoreModified = !preflightOnly
                };
                var path = Path.Combine(store.RootPath, preflightOnly ? "restore-preflight.json" : "diagnostic.json");
                LayoutStore.AtomicWriteText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }
            catch (Exception ex)
            {
                TryWriteStoreError("diagnostic-error.txt", ex.ToString());
                return 1;
            }
        }
        using var mutex = new Mutex(true, MainMutexName, out var created);
        if (!created)
        {
            if (!startup)
            {
                try { using var request = EventWaitHandle.OpenExisting(OpenEventName); request.Set(); }
                catch (WaitHandleCannotBeOpenedException)
                {
                    VaultDialog.Show(null, "桌面布局保险箱已在运行，可从任务栏通知区域打开。", "桌面布局保险箱");
                }
            }
            return 0;
        }
        Application.ThreadException += (_, e) => VaultDialog.Show(null, e.Exception.Message, "操作未完成", DialogKind.Warning);
        try
        {
            using var openRequest = new EventWaitHandle(false, EventResetMode.AutoReset, OpenEventName);
            using var exitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
            using var form = new MainForm();
            using var context = new ApplicationContext();
            form.FormClosed += (_, _) => context.ExitThread();
            if (startup) form.StartInTray(); else form.Show();
            var openListener = ThreadPool.RegisterWaitForSingleObject(openRequest, (_, _) =>
            {
                try { if (!form.IsDisposed && form.IsHandleCreated) form.BeginInvoke(form.OpenFromExternal); }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
            }, null, Timeout.Infinite, false);
            var exitListener = ThreadPool.RegisterWaitForSingleObject(exitRequest, (_, _) =>
            {
                try { if (!form.IsDisposed && form.IsHandleCreated) form.BeginInvoke(form.ExitFromExternal); }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { }
            }, null, Timeout.Infinite, false);
            try { Application.Run(context); }
            finally
            {
                using var openDone = new ManualResetEvent(false);
                if (openListener.Unregister(openDone)) openDone.WaitOne(TimeSpan.FromSeconds(2));
                using var exitDone = new ManualResetEvent(false);
                if (exitListener.Unregister(exitDone)) exitDone.WaitOne(TimeSpan.FromSeconds(2));
            }
            return 0;
        }
        catch (Exception e) { VaultDialog.Show(null, e.Message, "桌面布局保险箱", DialogKind.Error); return 1; }
    }

    private static int RenderPreview(string[] args, string flag, string path)
    {
        string? home = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
        DirectoryInfo? isolated = null;
        try
        {
            // Synthetic previews never need to open an existing store. Only an explicitly
            // requested layout can use the caller's configured, isolated collection source.
            int source = flag == "--render-collection-preview" ? IndexOfArg(args, "--collection-source") : -1;
            if (string.IsNullOrWhiteSpace(home) || source < 0)
            {
                isolated = Directory.CreateTempSubdirectory("dlv-render-");
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", isolated.FullName);
            }
            float scale = ParsePreviewScale(args);
            UiTheme.SetPreviewScaleForRender(scale);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            switch (flag)
            {
                case "--render-tray-menu-preview":
                    using (var menu = new TrayPopupMenu())
                    {
                        menu.PrepareOfflinePreview();
                        menu.UpdateStatus(3, 2, 2, "Ctrl+Alt+Shift+R", false);
                        menu.SetHighlight(VaultCommand.Restore);
                        menu.SavePreviewPng(path);
                        Report(menu, new { menu.StatusText, menu.CanUndo, menu.RescueShortcut, Highlighted = menu.Highlighted?.ToString() });
                    }
                    break;
                case "--render-dialog-preview":
                    using (var dialog = VaultDialog.CreatePreview())
                    {
                        dialog.PrepareOfflinePreview();
                        dialog.Show();
                        dialog.SavePreviewPng(path);
                        Report(dialog, new { Title = dialog.Text, dialog.CaptionHeight });
                    }
                    break;
                case "--render-history-preview":
                    HistoricalRecovery.RenderPreview(path);
                    break;
                case "--render-collection-preview":
                    CollectionPreset? preset = null;
                    if (source >= 0)
                    {
                        if (string.IsNullOrWhiteSpace(home) || source + 1 >= args.Length
                            || string.IsNullOrWhiteSpace(args[source + 1]) || args[source + 1].StartsWith("--", StringComparison.Ordinal))
                            throw new ArgumentException("预览指定布局需要设置隔离数据目录和布局 ID。");
                        var store = new LayoutStore();
                        using var dataLock = AcquireDataMutex(store.RootPath);
                        preset = CollectionProjection.FromSaved(store.LoadAll().Single(layout => layout.Id == args[source + 1]));
                    }
                    CollectionDialog.RenderPreview(path, preset);
                    break;
                default:
                    int tab = flag == "--render-rescue-preview" ? 1 : 0;
                    int subTab = IndexOfArg(args, "--rescue-subtab");
                    if (subTab >= 0 && subTab + 1 < args.Length && int.TryParse(args[subTab + 1], out int requested))
                        tab = Math.Clamp(requested, 0, 3);
                    using (var window = new MainForm(isRenderPreview: true, startOnRescueTab: flag != "--render-preview", initialRescueSubTab: tab))
                        window.RenderAndExit(path);
                    break;
            }
            return Environment.ExitCode;
        }
        catch (Exception e)
        {
            try { File.WriteAllText(path + ".error.txt", e.ToString()); } catch { }
            return 1;
        }
        finally
        {
            if (isolated is not null)
            {
                Environment.SetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME", home);
                isolated.Delete(recursive: true);
            }
            UiTheme.ReleaseResources();
        }

        void Report(ChromeForm window, object details)
        {
            var report = new
            {
                Success = true, Size = new { window.Width, window.Height }, window.DeviceDpi,
                UiTheme.PreviewScale, window.CornerRadius, Rounded = window.Region != null,
                RealWindowsTouched = false, Theme = "dark", Details = details
            };
            File.WriteAllText(Path.ChangeExtension(path, ".json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static int ExitRunningInstance()
    {
        try
        {
            using var probe = new Mutex(false, MainMutexName, out bool createdNew);
            if (createdNew) return 0;
            try
            {
                using var exitSignal = EventWaitHandle.OpenExisting(ExitEventName);
                exitSignal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            bool acquired = false;
            try { acquired = probe.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return 1;
            try { probe.ReleaseMutex(); } catch { }
            return 0;
        }
        catch { return 1; }
    }

    private static IDisposable AcquireDataMutex(string rootPath)
    {
        string normalized = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToUpperInvariant();
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        var mutex = new Mutex(false, "Local\\DesktopLayoutVault.Data-" + hash);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new TimeoutException("另一个实例正在访问数据目录，请稍后重试。");
            return new MutexLease(mutex);
        }
        catch
        {
            if (acquired) { try { mutex.ReleaseMutex(); } catch { } }
            mutex.Dispose();
            throw;
        }
    }

    private static void TryWriteStoreError(string fileName, string content)
    {
        try
        {
            string? configured = Environment.GetEnvironmentVariable("DESKTOP_LAYOUT_VAULT_HOME");
            string root = Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopLayoutVault")
                : Environment.ExpandEnvironmentVariables(configured));
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, fileName), content);
        }
        catch { }
    }

    private static bool HasArg(string[] args, string flag) =>
        args.Any(arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static int IndexOfArg(string[] args, string flag) =>
        Array.FindIndex(args, arg => arg.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static float ParsePreviewScale(string[] args)
    {
        int idx = IndexOfArg(args, "--preview-scale");
        if (idx >= 0 && idx + 1 < args.Length
            && float.TryParse(args[idx + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed))
        {
            return Math.Clamp(parsed, 1.0F, 2.5F);
        }
        return 1.0F;
    }

    private static string MainMutexName => "Local\\DesktopLayoutVault-" + Environment.UserName;
    private static string OpenEventName => "Local\\DesktopLayoutVault.Open-" + Environment.UserName;
    private static string ExitEventName => "Local\\DesktopLayoutVault.Exit-" + Environment.UserName;

    private sealed class MutexLease(Mutex mutex) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { mutex.ReleaseMutex(); } catch { }
            mutex.Dispose();
        }
    }
}
