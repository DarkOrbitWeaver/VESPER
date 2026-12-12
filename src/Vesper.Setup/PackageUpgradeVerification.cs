using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using VESPER;

namespace Vesper.Setup;

// Tests the actual embedded package with the production transaction, but
// substitutes registration and never obtains the real application's lock.
internal static class PackageUpgradeVerification
{
    internal static int Run()
    {
        string root = Directory.CreateTempSubdirectory("vesper-package-upgrade-").FullName;
        try
        {
            var paths = new InstallPaths(Path.Combine(root, "Programs"), Path.Combine(root, "VESPER"), Path.Combine(root, "StartMenu"));
            Directory.CreateDirectory(paths.App);
            Directory.CreateDirectory(paths.Data);
            File.WriteAllText(paths.Executable, "previous application");
            string history = Path.Combine(paths.Data, "vesper.db");
            File.WriteAllText(history, "previous history");
            WindowsInstallRegistration.CreateShortcut(paths);
            byte[] previousShortcut = File.ReadAllBytes(paths.Shortcut);
            var registration = new IsolatedRegistration(paths) { Version = "previous" };
            var transaction = new InstallTransaction(paths, registration);
            var manifest = InstallPayload.ReadManifest();
            string executable = Environment.ProcessPath ?? throw new IOException("Setup executable unavailable.");
            void Install(SetupMode mode = SetupMode.Install, IProgress<InstallProgress>? progress = null, CancellationToken ct = default)
            {
                using var archive = InstallPayload.Resource("Vesper.Setup.Payload.zip");
                transaction.Run(mode, new InstallPayload(archive, manifest), executable, progress, ct);
            }
            registration.FailNextInstall = true;
            try { Install(); throw new InvalidOperationException("Injected failure did not occur."); }
            catch (IOException ex) when (ex.Message == IsolatedRegistration.InjectedFailure) { }
            Require(File.ReadAllText(paths.Executable) == "previous application" && registration.Version == "previous",
                "Failed upgrade did not restore previous application and registration.");
            Require(!File.Exists(paths.Journal) && File.ReadAllText(history) == "previous history", "Rollback changed history or left a journal.");
            Require(File.ReadAllBytes(paths.Shortcut).SequenceEqual(previousShortcut), "Rollback did not restore the shortcut.");
            // Exercise the real installer window and transaction in an isolated tree.
            ApplicationConfiguration.Initialize();
            using (var window = new SetupWindow(SetupMode.Install, paths, VesperPalette.BotanicalDark,
                (progress, ct) => Install(SetupMode.Install, progress, ct)))
            {
                window.ShowInTaskbar = false;
                window.Show();
                window.Location = new Point(-10000, -10000);
                Task work = window.RunAttemptAsync();
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (!work.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(60))
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Require(work.IsCompletedSuccessfully, "The setup window did not finish its isolated install.");
                foreach (var button in window.Controls.OfType<VesperButton>())
                    if (button.Visible && button.Text == "Skip intro") button.PerformClick();
                Require(window.AcceptButton is VesperButton { Text: "Open VESPER" }, "Setup did not reach its successful UI state.");
                window.Close();
            }
            Require(registration.Version == manifest.Version && File.Exists(paths.Maintenance) && !File.Exists(paths.Setup), "Upgrade did not commit.");
            foreach (var file in manifest.Files)
            {
                string path = Path.Combine(paths.App, file.Path.Replace('/', Path.DirectorySeparatorChar));
                using var stream = File.OpenRead(path);
                Require(stream.Length == file.Size && Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase),
                    "Installed payload mismatch: " + file.Path);
            }
            Require(!File.Exists(paths.Journal) && File.ReadAllText(history) == "previous history", "Upgrade changed history or left a journal.");
            ShellShortcut.Verify(paths.Shortcut, paths.Executable, paths.App);
            // Deliberately damage an isolated installed file, then exercise real repair.
            File.WriteAllText(paths.Executable, "damaged application");
            Install(SetupMode.Repair);
            var app = manifest.Files.Single(f => f.Path.Equals("VESPER.exe", StringComparison.OrdinalIgnoreCase));
            using (var repaired = File.OpenRead(paths.Executable))
                Require(repaired.Length == app.Size && Convert.ToHexString(SHA256.HashData(repaired)).Equals(app.Sha256, StringComparison.OrdinalIgnoreCase), "Repair failed to restore the executable.");
            ShellShortcut.Verify(paths.Shortcut, paths.Executable, paths.App);
            transaction.Run(SetupMode.Uninstall, null, null, null, CancellationToken.None);
            Require(!Directory.Exists(paths.App) && registration.Version is null && !File.Exists(paths.Shortcut) && File.ReadAllText(history) == "previous history",
                "Uninstall did not preserve user data.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(root, true); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class IsolatedRegistration(InstallPaths paths) : IInstallRegistration
    {
        internal const string InjectedFailure = "Injected registration failure.";
        internal string? Version { get; set; }
        internal bool FailNextInstall { get; set; }
        public RegistrationSnapshot Capture() => new(Version is null ? null : Encoding.UTF8.GetBytes(Version),
            File.Exists(paths.Shortcut) ? File.ReadAllBytes(paths.Shortcut) : null,
            Enumerable.Range(0, NativeHostRegistration.BrowserKeys.Length + 9)
                .Select(_ => new SavedValue(RegistryValueKind.Unknown, null)).ToArray());
        public void Install(string version)
        {
            Version = version;
            WindowsInstallRegistration.CreateShortcut(paths);
            if (FailNextInstall) { FailNextInstall = false; throw new IOException(InjectedFailure); }
        }
        public void Uninstall()
        {
            Version = null;
            File.Delete(paths.Shortcut);
        }
        public void Restore(RegistrationSnapshot snapshot)
        {
            Version = snapshot.Manifest is null ? null : Encoding.UTF8.GetString(snapshot.Manifest);
            if (snapshot.Shortcut is not null) InstallTransaction.WriteAtomic(paths.Shortcut, snapshot.Shortcut);
            else File.Delete(paths.Shortcut);
        }
    }
}
