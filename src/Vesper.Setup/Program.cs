using System.Diagnostics;
using System.Security.Cryptography;
using VESPER;
using Vesper.Shared;

namespace Vesper.Setup;

internal static class Program
{

    internal static string InstanceMutexName => MaintenanceLock.InstanceMutexName;

    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--verify-package"])
        {
            Environment.ExitCode = VerifyPackage();
            return;
        }
        if (args is ["--verify-upgrade-package"])
        {
            Environment.ExitCode = PackageUpgradeVerification.Run();
            return;
        }
        ApplicationConfiguration.Initialize();
        var mode = args.Contains("--uninstall") ? SetupMode.Uninstall : args.Contains("--repair") ? SetupMode.Repair : SetupMode.Install;
        try
        {
            if (mode == SetupMode.Install && InstallPayload.ReadManifest().Version.EndsWith("-native-experimental", StringComparison.Ordinal))
            {
                if (MessageBox.Show("This experimental Native AOT build uses unsupported Windows Forms trimming. Installing it replaces the normal VESPER application; it does not create a second installation. Keep the previous supported installer and back up your VESPER settings and history before proceeding.\n\nContinue with the experimental installation?",
                    "VESPER — Experimental build", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
            }
            var paths = InstallPaths.ForUser();
            string executable = Environment.ProcessPath ?? throw new IOException("Windows could not locate setup.");
            if (executable.Equals(paths.Setup, StringComparison.OrdinalIgnoreCase))
            {
                StartMaintenanceWorker(executable, mode);
                return;
            }
            if (args.Length >= 3 && args[^2] == "--wait-for" && int.TryParse(args[^1], out int parent))
                WaitForLauncher(parent);
            VesperPalette palette = UiKit.Palette(UiKit.IsSystemDark(), botanical: true);
            VesperWindowChrome.ApplyNativeColors(palette);
            var transaction = new InstallTransaction(paths, new WindowsInstallRegistration(paths), AcquireAppLock);
            using var window = new SetupWindow(mode, paths, palette, (progress, ct, deleteUserData) =>
            {
                if (mode == SetupMode.Uninstall) transaction.Run(mode, null, null, progress, ct, deleteUserData);
                else
                {
                    using var package = InstallPayload.Resource("Vesper.Setup.Payload.zip");
                    transaction.Run(mode, new InstallPayload(package, InstallPayload.ReadManifest()), executable, progress, ct);
                }
            });
            Application.Run(window);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(ex.Message, "VESPER Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // Build-time smoke check: exercise the actual embedded resources without
    // opening the UI, registering the host, or touching an installed copy.
    private static int VerifyPackage()
    {
        string stage = Directory.CreateTempSubdirectory("vesper-package-check-").FullName;
        try
        {
            using var archive = InstallPayload.Resource("Vesper.Setup.Payload.zip");
            new InstallPayload(archive, InstallPayload.ReadManifest()).Extract(stage, null, CancellationToken.None);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally { Directory.Delete(stage, recursive: true); }
    }

    internal static IDisposable AcquireAppLock(CancellationToken ct) => MaintenanceLock.AcquireAppLock(ct);
    internal static IDisposable AcquireAppLock(string mutexName, Func<CancellationToken, Task<bool>> requestExit,
        TimeSpan releaseTimeout, CancellationToken ct = default) => MaintenanceLock.AcquireAppLock(mutexName, requestExit, releaseTimeout, ct);

    // Running outside the install directory lets Windows rename it during repair or uninstall.
    private static void StartMaintenanceWorker(string executable, SetupMode mode)
    {
        string cache = Path.Combine(Path.GetTempPath(), "VESPER Maintenance");
        InstallTransaction.CheckPath(cache);
        Directory.CreateDirectory(cache);
        using var source = File.OpenRead(executable);
        string digest = Convert.ToHexString(SHA256.HashData(source));
        string worker = Path.Combine(cache, digest + ".exe");
        InstallTransaction.CheckPath(worker);
        if (!File.Exists(worker) || FileDigest(worker) != digest)
        {
            string temp = worker + $".{Guid.NewGuid():N}.tmp";
            try
            {
                source.Position = 0;
                using (var copy = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    source.CopyTo(copy);
                if (FileDigest(temp) != digest) throw new IOException("Setup could not verify the temporary maintenance copy.");
                File.Move(temp, worker, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, WorkingDirectory = cache };
        start.ArgumentList.Add(mode == SetupMode.Uninstall ? "--uninstall" : "--repair");
        start.ArgumentList.Add("--wait-for");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var process = Process.Start(start) ?? throw new IOException("Setup could not open maintenance.");
    }

    private static string FileDigest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void WaitForLauncher(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId) return;
        try
        {
            using var launcher = Process.GetProcessById(pid);
            if (!launcher.WaitForExit(5000)) throw new IOException("Close the other setup window and try again.");
        }
        catch (ArgumentException) { }
    }
}
