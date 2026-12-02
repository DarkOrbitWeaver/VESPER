using System.Runtime.Versioning;

namespace VESPER;

[SupportedOSPlatform("linux")]
internal static class LinuxInstall
{
    private const string Marker = ".vesper-installation";
    private const string LauncherName = "io.github.DarkOrbitWeaver.VESPER.desktop";
    private const string LauncherMarker = "X-VESPER-Installer=true\n";
    private static readonly string[] Files =
        ["VESPER", "vesper-host", "libSkiaSharp.so", "libHarfBuzzSharp.so", "libe_sqlite3.so", "vesper.png", "LICENSE"];

    internal static string DataHome
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            return configured is not null && Path.IsPathFullyQualified(configured) ? configured
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }
    }

    internal static string AppDirectory(string dataHome) => Path.Combine(dataHome, "vesper-app");

    internal static void Install(string package, string dataHome, CancellationToken token)
    {
        string destination = AppDirectory(dataHome);
        string previous = destination + ".previous";
        string launcher = Path.Combine(dataHome, "applications", LauncherName);
        string extension = Path.Combine(package, "extension");
        foreach (string file in Files) RequireFile(Path.Combine(package, file));
        RequireFile(Path.Combine(extension, "manifest.json"));
        RequireFile(Path.Combine(extension, "background.js"));

        using var app = new Mutex(false, Program.InstanceMutexName);
        if (!Program.Own(app)) throw new InvalidOperationException("Quit VESPER, including its tray icon, then try again.");
        try
        {
            EnsureOwned(destination);
            EnsureOwned(previous);
            if (File.Exists(launcher) && !File.ReadAllText(launcher).Contains(LauncherMarker, StringComparison.Ordinal))
                throw new IOException("A launcher with this name already exists. Move it before installing VESPER.");

            if (Directory.Exists(previous))
            {
                if (Directory.Exists(destination)) Directory.Delete(previous, recursive: true);
                else Directory.Move(previous, destination);
            }

            Directory.CreateDirectory(dataHome);
            string stage = Path.Combine(dataHome, ".vesper-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                foreach (string name in Files)
                {
                    token.ThrowIfCancellationRequested();
                    string source = Path.Combine(package, name);
                    string target = Path.Combine(stage, name);
                    File.Copy(source, target);
                    File.SetUnixFileMode(target, File.GetUnixFileMode(source));
                }
                CopyExtension(extension, Path.Combine(stage, "extension"), token);
                File.WriteAllText(Path.Combine(stage, Marker), "VESPER\n");
                token.ThrowIfCancellationRequested();

                if (Directory.Exists(destination)) Directory.Move(destination, previous);
                bool installed = false;
                try
                {
                    Directory.Move(stage, destination);
                    installed = true;
                    NativeHostSetup.WriteManifest(launcher, DesktopEntry(destination));
                }
                catch
                {
                    if (installed) Directory.Delete(destination, recursive: true);
                    if (Directory.Exists(previous)) Directory.Move(previous, destination);
                    throw;
                }
                TryRemove(previous);
            }
            finally { TryRemove(stage); }
        }
        finally { app.ReleaseMutex(); }
    }

    private static void EnsureOwned(string directory)
    {
        if (!Path.Exists(directory) && new DirectoryInfo(directory).LinkTarget is null) return;
        if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget is not null
            || !File.Exists(Path.Combine(directory, Marker)))
            throw new IOException("VESPER setup does not own this folder: " + directory);
    }

    private static void RequireFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).LinkTarget is not null)
            throw new IOException("The installer is missing a bundled file: " + Path.GetFileName(path));
    }

    private static void CopyExtension(string source, string destination, CancellationToken token)
    {
        if (new DirectoryInfo(source).LinkTarget is not null)
            throw new IOException("The extension folder must be extracted with the setup files.");
        Directory.CreateDirectory(destination);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null) throw new IOException("The extension contains a symbolic link: " + entry.Name);
            string target = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo) CopyExtension(entry.FullName, target, token);
            else File.Copy(entry.FullName, target);
        }
    }

    private static void TryRemove(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine(ex.Message, "Clean up VESPER installation"); }
    }

    private static string DesktopEntry(string directory)
    {
        string command = Path.Combine(directory, "VESPER").Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("$", "\\$").Replace("`", "\\`").Replace("%", "%%");
        return "[Desktop Entry]\nType=Application\nName=VESPER\nComment=Download manager\n"
            + "Exec=" + DesktopValue("\"" + command + "\"") + "\n"
            + "Icon=" + DesktopValue(Path.Combine(directory, "vesper.png")) + "\n"
            + "Terminal=false\nCategories=Network;FileTransfer;\nStartupNotify=true\nStartupWMClass=VESPER\n"
            + LauncherMarker;
    }

    private static string DesktopValue(string text) =>
        text.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
}
