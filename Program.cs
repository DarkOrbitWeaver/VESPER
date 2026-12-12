using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Vesper.Engine;

namespace VESPER
{
    internal static class Program
    {
        internal static string InstanceMutexName => @"Local\" + BridgePipe.NameForCurrentUser("VESPER.SingleInstance");
        internal static string ShowEventName => @"Local\" + BridgePipe.NameForCurrentUser("VESPER.Show");

        [STAThread]
        static void Main(string[] args)
        {
            if (args.Contains("--ui-preview", StringComparer.OrdinalIgnoreCase))
            {
                ApplicationConfiguration.Initialize();
                BotanicalPreview.Run(args);
                return;
            }

            string? torrent = args is ["--open-torrent", string operand] && TorrentShellActivation.Valid(operand) ? operand : null;
            if (args.Contains("--open-torrent") && torrent is null)
            {
                MessageBox.Show("Choose a valid local torrent file or magnet link.", "VESPER", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            bool background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
            using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            // Background launches can race while Chrome sends several requests.
            using var mutex = new Mutex(true, InstanceMutexName, out bool firstInstance);
            if (!firstInstance)
            {
                if (torrent is not null)
                {
                    if (!TorrentShellActivation.ForwardAsync(TorrentShellActivation.PipeName, torrent).GetAwaiter().GetResult())
                        MessageBox.Show("VESPER could not accept this torrent. Finish any open torrent dialog and try again.", "VESPER");
                }
                else if (!background) showEvent.Set();
                return;
            }

            ApplicationConfiguration.Initialize();
            VesperPreferences preferences = SettingsStore.Load();
            VesperMessageBox.StartupPalette = UiKit.Palette(preferences);
            VesperWindowChrome.ApplyNativeColors(VesperMessageBox.StartupPalette);
            if (SettingsStore.LoadWarning is { } warning)
                VesperMessageBox.Show(warning, "VESPER settings", MessageBoxButtons.OK, MessageBoxIcon.Information);

            Form1 form;
            try
            {
                form = Form1.StartWithEngine(preferences, background, () => EngineHost.Start(preferences), engine =>
                {
                    if (engine.RecoveredFromCorruptDatabase)
                        VesperMessageBox.Show("The download database was damaged. It was kept as " + Path.GetFileName(engine.CorruptDatabaseBackup) +
                            " and a new one was created. Partial downloads that have recovery files appear as \"Needs a new link\".",
                            "VESPER recovered", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                });
            }
            catch (StoreTooNewException ex)
            {
                VesperMessageBox.Show(ex.Message + "\n\nInstall the newer VESPER, or restore the backup next to the database.",
                    "VESPER cannot start", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            catch (CryptographicException ex)
            {
                VesperMessageBox.Show("VESPER could not read protected download data. The database was left unchanged. " +
                    "Open VESPER with the Windows account that created the data, or restore a known-good database backup.\n\n" + ex.Message,
                    "VESPER cannot start", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                VesperMessageBox.Show("VESPER could not open its download database:\n" + ex.Message, "VESPER cannot start",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }


            // Event-driven (no polling): a second launch signals this wait handle.
            RegisteredWaitHandle showWait = ThreadPool.RegisterWaitForSingleObject(showEvent,
                (_, _) => form.RequestShow(), null, Timeout.Infinite, executeOnlyOnce: false);
            // The desktop and its pipe are ready before optional registration
            // maintenance. No worker, timer, or registry work before the message loop.
            EventHandler? registration = null;
            registration = (_, _) =>
            {
                if (!form.CanRunStartupMaintenance)
                {
                    if (form.IsDisposed || form.Disposing) Application.Idle -= registration;
                    return;
                }
                Application.Idle -= registration;
                if (NativeHostSetup.HostPresent && (NativeHostSetup.IsInstalledApp || NativeHostSetup.HasDevelopmentRegistration))
                    _ = NativeHostSetup.Register(); // Register checks ownership and current status; settings can retry.
            };
            Application.Idle += registration;
            using var activationStop = new CancellationTokenSource();
            Task? activation = null;
            // The form handle must exist before accepting a shell request.
            form.HandleCreated += (_, _) => activation ??= TorrentShellActivation.ServeAsync(
                TorrentShellActivation.PipeName, form.RequestTorrentFromShell, activationStop.Token);
            if (form.IsHandleCreated) activation = TorrentShellActivation.ServeAsync(
                TorrentShellActivation.PipeName, form.RequestTorrentFromShell, activationStop.Token);
            if (torrent is not null) form.Shown += (_, _) => form.RequestTorrentFromShell(torrent);
            try { Application.Run(form); }
            finally
            {
                Application.Idle -= registration;
                showWait.Unregister(null);
                activationStop.Cancel();
                try { activation?.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
        }
    }
}
