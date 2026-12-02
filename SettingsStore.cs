using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Engine;

namespace VESPER;

/// <summary>
/// Saves preferences as JSON by replacing the previous file. If settings are unreadable, it tries to keep a numbered backup.
/// </summary>
internal static partial class SettingsStore
{
    [JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(VesperPreferences))]
    internal sealed partial class SettingsJson : JsonSerializerContext;

    private static string Directory_ => EngineHost.DataDirectory;

    /// <summary>Set when the previous settings file could not be read; shown to the user once at startup.</summary>
    public static string? LoadWarning { get; private set; }

    public static VesperPreferences Load()
    {
        return Load(Directory_);
    }

    internal static VesperPreferences Load(string directory)
    {
        string settingsPath = Path.Combine(directory, "settings.json");
        string legacyPath = Path.Combine(directory, "ui-preview-settings.json");
        string path = File.Exists(settingsPath) ? settingsPath : legacyPath;
        if (!File.Exists(path)) return new VesperPreferences();
        try
        {
            VesperPreferences preferences = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJson.Default.VesperPreferences)
                ?? new VesperPreferences();
            if (PathSafety.TryGetFullPath(preferences.DefaultFolder, out string folder, out _))
                preferences.DefaultFolder = folder;
            preferences.SiteRules = SiteRule.Normalize(preferences.SiteRules);
            return preferences;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                string bad = NextBackupPath(path);
                File.Move(path, bad);
                LoadWarning = $"VESPER could not read its settings file ({ex.Message}). It was kept as {Path.GetFileName(bad)} and defaults are in use.";
            }
            catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException)
            { LoadWarning = "VESPER could not read its settings file and is using defaults."; }
            return new VesperPreferences();
        }
    }

    /// <summary>Returns an error message, or null on success. A failed save never loses the previous file.</summary>
    public static string? Save(VesperPreferences preferences)
        => Save(preferences, Directory_);

    internal static string? Save(VesperPreferences preferences, string directory)
    {
        string path = Path.Combine(directory, "settings.json");
        string temp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            preferences.SiteRules = SiteRule.Normalize(preferences.SiteRules);
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, preferences, SettingsJson.Default.VesperPreferences);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static string NextBackupPath(string path)
    {
        string backup = path + ".bad";
        for (int suffix = 1; File.Exists(backup); suffix++)
            backup = path + ".bad." + suffix;
        return backup;
    }
}
