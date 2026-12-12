using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Vesper.Setup;

namespace Vesper.Maintenance;

// No runtime or installation archive is retained. The shared transactional
// uninstaller preserves download files and user data unless explicitly opted in.
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--verify-maintenance"]) return VerifyMaintenance();
        try
        {
            var paths = InstallPaths.ForUser();
            string executable = Environment.ProcessPath ?? throw new IOException("Cannot locate maintenance.");
            if (string.Equals(executable, paths.Maintenance, StringComparison.OrdinalIgnoreCase))
            {
                if (args is not ["--uninstall"]) return 1;
                LaunchWorker(executable);
                return 0;
            }

            if (args is not ["--worker", string parent] || !int.TryParse(parent, out int pid)
                || pid <= 0 || pid == Environment.ProcessId
                || !IsMaintenanceWorker(executable)) return 1;
            try
            {
                using var launcher = Process.GetProcessById(pid);
                if (!launcher.WaitForExit(5000)) throw new IOException("Close the maintenance launcher and try again.");
            }
            catch (ArgumentException) { }
            if (Prompt("Uninstall VESPER? Your downloaded files will be kept.", 0x124) != 6) return 0;
            bool removeData = Prompt("Also remove VESPER settings and download history? Downloaded files will be kept.", 0x124) == 6;
            var transaction = new InstallTransaction(paths, new WindowsInstallRegistration(paths), MaintenanceLock.AcquireAppLock);
            transaction.Run(SetupMode.Uninstall, null, null, null, CancellationToken.None, removeData);
            Prompt("VESPER has been uninstalled. Your downloaded files were kept.", 0x40);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            Prompt(ex.Message, 0x10);
            return 1;
        }
    }

    private static int VerifyMaintenance()
    {
        string root = Directory.CreateTempSubdirectory("vesper-maintenance-qa-").FullName;
        string registry = @"Software\VESPER.Tests\" + Guid.NewGuid().ToString("N");
        try
        {
            var paths = new InstallPaths(Path.Combine(root, "Programs"), Path.Combine(root, "Data"), Path.Combine(root, "Menu"));
            Directory.CreateDirectory(paths.App);
            Directory.CreateDirectory(paths.Data);
            File.WriteAllText(paths.Executable, "isolated fixture");
            File.WriteAllText(paths.Maintenance, "maintenance fixture");
            File.WriteAllText(Path.Combine(paths.Data, "vesper.db"), "history");
            var registration = new WindowsInstallRegistration(paths, registry);
            var before = registration.Capture();
            registration.Install("fixture");
            foreach (var entry in TorrentAssociations.Entries(paths))
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registry + @"\" + entry.Key);
                if (!Equals(key?.GetValue(entry.Name), entry.Value)) throw new IOException("Association registration mismatch.");
            }
            registration.Restore(before);
            foreach (var entry in TorrentAssociations.Entries(paths))
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registry + @"\" + entry.Key);
                if (key?.GetValue(entry.Name) is not null) throw new IOException("Association rollback mismatch.");
            }
            registration.Install("fixture");
            new InstallTransaction(paths, registration).Run(SetupMode.Uninstall, null, null, null, CancellationToken.None);
            if (Directory.Exists(paths.App) || File.ReadAllText(Path.Combine(paths.Data, "vesper.db")) != "history")
                throw new IOException("Maintenance uninstall did not preserve history.");
            foreach (var entry in TorrentAssociations.Entries(paths))
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(registry + @"\" + entry.Key);
                if (key?.GetValue(entry.Name) is not null) throw new IOException("Association uninstall mismatch.");
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(registry, throwOnMissingSubKey: false);
            Directory.Delete(root, true);
        }
    }

    private static string Cache => Path.Combine(Path.GetTempPath(), "VESPER Maintenance");
    private static bool IsMaintenanceWorker(string path) =>
        string.Equals(Path.GetDirectoryName(path), Cache, StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(path).StartsWith("compact-", StringComparison.OrdinalIgnoreCase);

    private static void LaunchWorker(string source)
    {
        InstallTransaction.CheckPath(Cache);
        Directory.CreateDirectory(Cache);
        using var input = File.OpenRead(source);
        string digest = Convert.ToHexString(SHA256.HashData(input));
        string worker = Path.Combine(Cache, "compact-" + digest + ".exe");
        InstallTransaction.CheckPath(worker);
        bool valid = false;
        if (File.Exists(worker))
        {
            using var existing = File.OpenRead(worker);
            valid = Convert.ToHexString(SHA256.HashData(existing)) == digest;
        }
        if (!valid)
        {
            string temporary = worker + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                input.Position = 0;
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    input.CopyTo(output);
                    output.Flush(true);
                }
                using (var verify = File.OpenRead(temporary))
                    if (Convert.ToHexString(SHA256.HashData(verify)) != digest)
                        throw new IOException("Maintenance copy failed verification.");
                File.Move(temporary, worker, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        // Clean only our obsolete verified-worker naming pattern. A running
        // previous process may keep its file locked; that does not block uninstall.
        foreach (string old in Directory.EnumerateFiles(Cache, "compact-*.exe"))
        {
            if (string.Equals(old, worker, StringComparison.OrdinalIgnoreCase)) continue;
            try { InstallTransaction.CheckPath(old); File.Delete(old); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var start = new ProcessStartInfo(worker) { UseShellExecute = false, WorkingDirectory = Cache };
        start.ArgumentList.Add("--worker");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var child = Process.Start(start) ?? throw new IOException("Could not start maintenance.");
    }

    private static int Prompt(string text, uint flags) => MessageBoxW(0, text, "VESPER Maintenance", flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(nint owner, string text, string caption, uint type);
}
