using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using VESPER;

namespace Vesper.Setup;

internal sealed class WindowsInstallRegistration(InstallPaths paths, string? registryPrefix = null) : IInstallRegistration
{
    private const string AppsKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\VESPER";
    private static readonly string[] AppValues = ["DisplayName", "DisplayVersion", "Publisher", "InstallLocation",
        "DisplayIcon", "UninstallString", "ModifyPath", "NoModify", "NoRepair"];
    private static readonly (string Key, string Name)[] Values = [.. NativeHostRegistration.BrowserKeys.Select(k => (k, "")),
        .. AppValues.Select(n => (AppsKey, n))];

    public RegistrationSnapshot Capture() => new(ReadFile(paths.Manifest), ReadFile(paths.Shortcut),
        Values.Select(value => ReadValue(value.Key, value.Name)).ToArray(),
        TorrentAssociations.Entries(paths).Select(value => ReadValue(value.Key, value.Name)).ToArray());

    public void Install(string version)
    {
        InstallTransaction.WriteAtomic(paths.Manifest, Encoding.UTF8.GetBytes(NativeHostRegistration.Manifest(paths.Host)));
        CreateShortcut(paths);
        foreach (string key in NativeHostRegistration.BrowserKeys) SetValue(key, "", paths.Manifest);

        bool compact = File.Exists(paths.Maintenance);
        string command = $"\"{(compact ? paths.Maintenance : paths.Setup)}\"";
        object[] app = ["VESPER", version, "DarkOrbitWeaver", paths.App, paths.Executable, command + " --uninstall",
            compact ? "" : command + " --repair", compact ? 1 : 0, compact ? 1 : 0];
        for (int i = 0; i < AppValues.Length; i++) SetValue(AppsKey, AppValues[i], app[i]);
        foreach (var (key, name, value) in TorrentAssociations.Entries(paths)) SetValue(key, name, value);
        NotifyAssociations();
    }
    public void Uninstall()
    {
        byte[]? manifest = ReadFile(paths.Manifest);
        if (manifest is not null && IsOurHost(manifest))
        {
            foreach (string key in NativeHostRegistration.BrowserKeys)
                if (ReadValue(key, "").Value is { ValueKind: JsonValueKind.String } saved
                    && string.Equals(saved.GetString(), paths.Manifest, StringComparison.OrdinalIgnoreCase))
                    DeleteValue(key, "");
            File.Delete(paths.Manifest);
        }
        if (ReadValue(AppsKey, "InstallLocation").Value is { ValueKind: JsonValueKind.String } location
            && string.Equals(location.GetString(), paths.App, StringComparison.OrdinalIgnoreCase))
            foreach (string name in AppValues) DeleteValue(AppsKey, name);
        foreach (var (key, name, value) in TorrentAssociations.Entries(paths))
            if (ReadValue(key, name).Value is { ValueKind: JsonValueKind.String } saved
                && string.Equals(saved.GetString(), value, StringComparison.OrdinalIgnoreCase))
                DeleteValue(key, name);
        NotifyAssociations();
        InstallTransaction.CheckPath(paths.Shortcut);
        File.Delete(paths.Shortcut);
    }

    public void Restore(RegistrationSnapshot snapshot)
    {
        if (snapshot.Values.Length != Values.Length) throw new InvalidDataException("The setup recovery record is incomplete.");
        for (int i = 0; i < Values.Length; i++)
            RestoreValue(Values[i].Key, Values[i].Name, snapshot.Values[i]);
        if (snapshot.Associations is { } associations)
        {
            var entries = TorrentAssociations.Entries(paths);
            if (associations.Length != entries.Length) throw new InvalidDataException("Invalid association recovery record.");
            for (int i = 0; i < entries.Length; i++)
                RestoreValue(entries[i].Key, entries[i].Name, associations[i]);
        }
        RestoreFile(paths.Manifest, snapshot.Manifest);
        RestoreFile(paths.Shortcut, snapshot.Shortcut);
        NotifyAssociations();
    }

    private void RestoreValue(string key, string name, SavedValue saved)
    {
            if (saved.Value is not JsonElement value)
            {
                DeleteValue(key, name);
                return;
            }
            object? decoded = saved.Kind switch
            {
                RegistryValueKind.String or RegistryValueKind.ExpandString => value.GetString(),
                RegistryValueKind.DWord => value.GetInt32(),
                RegistryValueKind.QWord => value.GetInt64(),
                RegistryValueKind.Binary or RegistryValueKind.None => value.GetBytesFromBase64(),
                RegistryValueKind.MultiString => value.Deserialize(SetupJsonContext.Default.StringArray),
                _ => null
            };
            if (decoded is null) throw new InvalidDataException("Setup could not restore a saved registry value.");
            SetValue(key, name, decoded, saved.Kind);
    }

    private void NotifyAssociations()
    {
        if (registryPrefix is null) SHChangeNotify(0x08000000, 0, 0, 0);
    }
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, nint item1, nint item2);

    private string RegistryPath(string path) => registryPrefix is null ? path : registryPrefix + @"\" + path;

    private bool IsOurHost(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.TryGetProperty("path", out var host) && host.ValueKind == JsonValueKind.String
                && string.Equals(host.GetString(), paths.Host, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException) { return false; }
    }

    internal static void CreateShortcut(InstallPaths paths)
    {
        InstallTransaction.CheckPath(paths.Shortcut);
        Directory.CreateDirectory(paths.StartMenu);
        string temp = Path.Combine(paths.StartMenu, $"VESPER-{Guid.NewGuid():N}.lnk");
        try
        {
            ShellShortcut.Create(temp, paths.Executable, paths.App);
            File.Move(temp, paths.Shortcut, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static byte[]? ReadFile(string path)
    {
        InstallTransaction.CheckPath(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 1024 * 1024) throw new IOException("A setup registration file is too large to back up.");
        return File.ReadAllBytes(path);
    }

    private static void RestoreFile(string path, byte[]? content)
    {
        if (content is not null) InstallTransaction.WriteAtomic(path, content);
        else
        {
            InstallTransaction.CheckPath(path);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private SavedValue ReadValue(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath(path));
        object? value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null) return new(RegistryValueKind.Unknown, null);
        return new(key!.GetValueKind(name), SerializeRegistryValue(value));
    }

    internal static JsonElement SerializeRegistryValue(object value) => value switch
    {
        string text => JsonSerializer.SerializeToElement(text, SetupJsonContext.Default.String),
        string[] strings => JsonSerializer.SerializeToElement(strings, SetupJsonContext.Default.StringArray),
        int number => JsonSerializer.SerializeToElement(number, SetupJsonContext.Default.Int32),
        long number => JsonSerializer.SerializeToElement(number, SetupJsonContext.Default.Int64),
        byte[] bytes => JsonSerializer.SerializeToElement(bytes, SetupJsonContext.Default.ByteArray),
        _ => throw new InvalidDataException("Setup cannot safely back up this registry value type.")
    };

    private void SetValue(string path, string name, object value, RegistryValueKind kind = RegistryValueKind.Unknown)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryPath(path));
        key.SetValue(name, value, kind);
    }

    private void DeleteValue(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath(path), writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}
