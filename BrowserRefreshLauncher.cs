using System.Diagnostics;

namespace VESPER;

// Open a trusted extension-owned bootstrap tab. The desktop ticket never goes
// into the website URL, and there is no local web server or background service.
internal static class BrowserRefreshLauncher
{
    internal static bool Open(Guid ticket)
    {
        string[] roots = [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        foreach (string root in roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
            if (!File.Exists(path)) continue;
            var start = new ProcessStartInfo(path) { UseShellExecute = false };
            start.ArgumentList.Add($"chrome-extension://{NativeHostSetup.ExtensionId}/refresh.html#{ticket:D}");
            using Process? process = Process.Start(start);
            return process is not null;
        }
        return false;
    }
}
