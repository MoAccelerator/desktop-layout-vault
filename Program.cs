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
        if (HasArg(args, "--self-test")) return Verification.Run();
        var collectionRenderIndex = IndexOfArg(args, "--render-collection-preview");
        if (collectionRenderIndex >= 0 && collectionRenderIndex + 1 < args.Length)
        {
            string outputPath = Path.GetFullPath(args[collectionRenderIndex + 1]);
            try
            {
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                int sourceIndex = IndexOfArg(args, "--collection-source");
                CollectionPreset preset;
                if (sourceIndex >= 0 && sourceIndex + 1 < args.Length)
                    preset = CollectionProjection.FromSaved(store.LoadAll().Single(layout => layout.Id == args[sourceIndex + 1]));
                else
                {
                    var raw = HistoricalRecovery.FindFirstValidRecoveredPath(store.RootPath)
                        ?? throw new FileNotFoundException("未找到可预览的合法历史网格记录。");
                    preset = CollectionProjection.FromRecovered(raw);
                }
                CollectionDialog.ShowDialog(null, store, preset, outputPath);
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(outputPath + ".error.txt", e.ToString()); } catch { }
                return 1;
            }
        }
        var historyRenderIndex = IndexOfArg(args, "--render-history-preview");
        if (historyRenderIndex >= 0 && historyRenderIndex + 1 < args.Length)
        {
            string outputPath = Path.GetFullPath(args[historyRenderIndex + 1]);
            try
            {
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                HistoricalRecovery.ShowDialog(null, store, outputPath);
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(outputPath + ".error.txt", e.ToString()); } catch { }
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
        var mainRenderIndex = IndexOfArg(args, "--render-preview");
        if (mainRenderIndex >= 0 && mainRenderIndex + 1 < args.Length)
        {
            string outputPath = Path.GetFullPath(args[mainRenderIndex + 1]);
            try
            {
                float scale = ParsePreviewScale(args);
                UiTheme.SetPreviewScaleForRender(scale);
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                Application.Run(new MainForm(outputPath, previewScale: scale));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(outputPath + ".error.txt", e.ToString()); } catch { }
                return 1;
            }
        }
        var rescueRenderIndex = IndexOfArg(args, "--render-rescue-preview");
        if (rescueRenderIndex >= 0 && rescueRenderIndex + 1 < args.Length)
        {
            string outputPath = Path.GetFullPath(args[rescueRenderIndex + 1]);
            try
            {
                float scale = ParsePreviewScale(args);
                UiTheme.SetPreviewScaleForRender(scale);
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                Application.Run(new MainForm(outputPath, startOnRescueTab: true, initialRescueSubTab: 1, previewScale: scale));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(outputPath + ".error.txt", e.ToString()); } catch { }
                return 1;
            }
        }
        var driftRenderIndex = IndexOfArg(args, "--render-drift-preview");
        if (driftRenderIndex >= 0 && driftRenderIndex + 1 < args.Length)
        {
            string outputPath = Path.GetFullPath(args[driftRenderIndex + 1]);
            try
            {
                float scale = ParsePreviewScale(args);
                UiTheme.SetPreviewScaleForRender(scale);
                var store = new LayoutStore();
                using var dataLock = AcquireDataMutex(store.RootPath);
                Application.Run(new MainForm(outputPath, startOnRescueTab: true, initialRescueSubTab: 0, previewScale: scale));
                return 0;
            }
            catch (Exception e)
            {
                try { File.WriteAllText(outputPath + ".error.txt", e.ToString()); } catch { }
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
                    MessageBox.Show("桌面布局保险箱已在运行，可从任务栏通知区域打开。", "桌面布局保险箱", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            return 0;
        }
        Application.ThreadException += (_, e) => MessageBox.Show(e.Exception.Message, "操作未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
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
        catch (Exception e) { MessageBox.Show(e.Message, "桌面布局保险箱", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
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
            && float.TryParse(args[idx + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed))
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
