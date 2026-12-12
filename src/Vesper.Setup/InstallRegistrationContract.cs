using System.Text.Json;
using Microsoft.Win32;
using VESPER;

namespace Vesper.Setup;

internal sealed record InstallPaths(string Programs, string Data, string StartMenu)
{
    internal string App => Path.Combine(Programs, "VESPER");
    internal string Executable => Path.Combine(App, "VESPER.exe");
    internal string Host => Path.Combine(App, "vesper-host.exe");
    internal string Maintenance => Path.Combine(App, "VESPER-Maintenance.exe");
    internal string Setup => Path.Combine(App, InstallPayload.SetupName);
    internal string Journal => App + ".setup.json";
    internal string Lock => App + ".setup.lock";
    internal string Manifest => NativeHostRegistration.ManifestPath(Data);
    internal string Shortcut => Path.Combine(StartMenu, "VESPER.lnk");

    internal static InstallPaths ForUser()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string menu = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (!Path.IsPathFullyQualified(local) || !Path.IsPathFullyQualified(menu))
            throw new IOException("Windows could not locate this account's installation folders.");
        return new(Path.Combine(local, "Programs"), Path.Combine(local, "VESPER"), menu);
    }
}

internal sealed record SavedValue(RegistryValueKind Kind, JsonElement? Value);
internal sealed record RegistrationSnapshot(byte[]? Manifest, byte[]? Shortcut, SavedValue[] Values, SavedValue[]? Associations = null);

internal interface IInstallRegistration
{
    RegistrationSnapshot Capture();
    void Install(string version);
    void Uninstall();
    void Restore(RegistrationSnapshot snapshot);
}
