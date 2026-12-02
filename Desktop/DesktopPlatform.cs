using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace VESPER;

internal static class DesktopPlatform
{
    private static Process? _inhibitor;

    internal static bool SupportsTray()
    {
        if (OperatingSystem.IsWindows()) return true;
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))) return false;
        try
        {
            using Process? process = Start("gdbus", true, "call", "--session", "--timeout", "1", "--dest",
                "org.freedesktop.DBus", "--object-path", "/org/freedesktop/DBus",
                "--method", "org.freedesktop.DBus.NameHasOwner", "org.kde.StatusNotifierWatcher");
            return process is not null && process.WaitForExit(300) && process.ExitCode == 0
                && process.StandardOutput.ReadToEnd().Contains("true", StringComparison.Ordinal);
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    internal static void ShowFolder(string folder, string? file = null)
    {
        if (OperatingSystem.IsWindows())
        {
            if (file is not null)
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = false })?.Dispose();
            else Start("explorer.exe", false, folder)?.Dispose();
        }
        else
        {
            // FileManager1 can highlight a file. Fall back to opening the containing folder.
            if (file is null)
                OpenPath(folder);
            else
                _ = Task.Run(() =>
                {
                    try
                    {
                        using Process? process = Start("gdbus", true, "call", "--session", "--timeout", "2",
                            "--dest", "org.freedesktop.FileManager1", "--object-path", "/org/freedesktop/FileManager1",
                            "--method", "org.freedesktop.FileManager1.ShowItems", $"['{new Uri(file).AbsoluteUri.Replace("'", "%27")}']", "");
                        if (process is not null && process.WaitForExit(2500) && process.ExitCode == 0) return;
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    try { OpenPath(folder); }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                    { Trace.WriteLine(ex.Message, "Open containing folder"); }
                });
        }
    }

    internal static void OpenPath(string path)
    {
        using Process? process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    internal static void Trash(string path)
    {
        using Process? process = Start("gio", true, "trash", "--", Path.GetFullPath(path));
        if (process is null) throw new IOException("The system trash service could not be started.");
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new IOException(string.IsNullOrWhiteSpace(error) ? "The system trash service rejected the file." : error.Trim());
    }

    internal static void InhibitSleep(bool hold)
    {
        if (!hold)
        {
            if (_inhibitor is { } process)
            {
                process.StandardInput.Close();
                process.Dispose();
                _inhibitor = null;
            }
            return;
        }
        if (_inhibitor is { HasExited: false }) return;
        _inhibitor?.Dispose();
        try
        {
            var info = new ProcessStartInfo("systemd-inhibit")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "--what=sleep", "--mode=block", "--who=VESPER", "--why=Downloads are active", "cat" })
                info.ArgumentList.Add(argument);
            _inhibitor = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex) { Trace.WriteLine(ex.Message, "Sleep inhibitor"); }
    }

    internal static bool RequestPower(string action)
    {
        try
        {
            using Process? process = Start("systemctl", true, action);
            return process is not null && process.WaitForExit(2000) && process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    internal static void PlayCompletionSound()
    {
        if (OperatingSystem.IsWindows()) { _ = MessageBeep(0); return; }
        try { Start("canberra-gtk-play", true, "--id", "complete")?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal static void SendNotification(string title, string detail)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { Start("notify-send", false, "--app-name=VESPER", "--expire-time=5000", "--", title, detail)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal static void RequestAttention(Window window)
    {
        if (OperatingSystem.IsWindows() && window.TryGetPlatformHandle() is { Handle: var hwnd })
            _ = FlashWindow(hwnd, true);
    }

    private static Process? Start(string file, bool capture, params string[] arguments)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false, RedirectStandardOutput = capture, RedirectStandardError = capture
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info);
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint type);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool invert);
}
