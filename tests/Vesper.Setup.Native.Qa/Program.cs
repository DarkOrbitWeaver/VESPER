using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Vesper.Setup;

// Isolated executable qualification of the same transaction source used by
// First Flight. Never use ForUser, live registry, or the real instance mutex.
if (args.Length != 1)
{
    Console.Error.WriteLine("Usage: vesper-setup-native-qa <fixture extension manifest>");
    return 2;
}

byte[] extension = File.ReadAllBytes(args[0]);
string root = Directory.CreateTempSubdirectory("vesper-native-setup-qa-").FullName;
try
{
    var paths = new InstallPaths(Path.Combine(root, "Programs"), Path.Combine(root, "VESPER"), Path.Combine(root, "Menu"));
    Directory.CreateDirectory(paths.Data);
    string settings = Path.Combine(paths.Data, "settings.json");
    string media = Path.Combine(paths.Data, "downloaded.bin");
    File.WriteAllText(settings, "fixture preferences");
    File.WriteAllText(media, "fixture media");
    string setupSource = Path.Combine(root, "fixture-setup.exe");
    File.WriteAllText(setupSource, "fixture offline repair source");
    var registration = new FixtureRegistration();
    var transaction = new InstallTransaction(paths, registration, ct => new FixtureLock(ct));

    void Install(string version, SetupMode mode, bool badHash = false)
    {
        var entries = new Dictionary<string, byte[]>
        {
            ["VESPER.exe"] = Encoding.UTF8.GetBytes("app-" + version),
            ["vesper-host.exe"] = Encoding.UTF8.GetBytes("host-" + version),
            ["extension/manifest.json"] = extension
        };
        PayloadManifest manifest = new(version, entries.Select(pair => new PayloadFile(
            pair.Key, pair.Value.LongLength,
            badHash && pair.Key == "VESPER.exe" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(pair.Value)))).ToArray());
        using var manifestStream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, SetupJsonContext.Default.PayloadManifest));
        manifest = InstallPayload.ReadManifest(manifestStream);
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, value) in entries)
            {
                using var output = zip.CreateEntry(name).Open();
                output.Write(value);
            }
        bytes.Position = 0;
        transaction.Run(mode, new InstallPayload(bytes, manifest), setupSource, null, CancellationToken.None);
    }

    Install("1.0", SetupMode.Install);
    Require(File.ReadAllText(paths.Executable) == "app-1.0" && registration.Version == "1.0", "initial install");
    Require(File.ReadAllBytes(paths.Setup).SequenceEqual(File.ReadAllBytes(setupSource)), "offline maintenance copy");

    File.Delete(paths.Host);
    Install("1.0", SetupMode.Repair);
    Require(File.ReadAllText(paths.Host) == "host-1.0", "repair missing file");

    try { Install("2.0", SetupMode.Install, badHash: true); throw new Exception("Invalid package accepted."); }
    catch (InvalidDataException) { }
    Require(File.ReadAllText(paths.Executable) == "app-1.0" && registration.Version == "1.0", "bad digest preserves install");

    registration.FailNextInstall = true;
    try { Install("2.0", SetupMode.Install); throw new Exception("Registration failure ignored."); }
    catch (IOException ex) when (ex.Message == FixtureRegistration.Failure) { }
    Require(File.ReadAllText(paths.Executable) == "app-1.0" && registration.Version == "1.0", "post-swap rollback");
    Require(!File.Exists(paths.Journal), "journal settled");

    Install("2.0", SetupMode.Install);
    Require(File.ReadAllText(paths.Executable) == "app-2.0" && registration.Version == "2.0", "upgrade");
    transaction.Run(SetupMode.Uninstall, null, null, null, CancellationToken.None);
    Require(!Directory.Exists(paths.App) && registration.Version is null, "uninstall");
    Require(File.ReadAllText(settings) == "fixture preferences" && File.ReadAllText(media) == "fixture media", "user files preserved");

    Install("2.0", SetupMode.Install);
    transaction.Run(SetupMode.Uninstall, null, null, null, CancellationToken.None, deleteUserData: true);
    Require(!File.Exists(settings) && File.ReadAllText(media) == "fixture media", "opt-in deletion scope");
    Require(!Directory.Exists(paths.App) && !File.Exists(paths.Journal), "final clean transaction");
    Console.WriteLine("Native transaction QA passed: install, repair, bad digest, rollback, upgrade, both uninstall modes.");
    return 0;
}
finally { Directory.Delete(root, recursive: true); }

static void Require(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("Native transaction QA failed: " + name);
}

sealed class FixtureLock : IDisposable
{
    internal FixtureLock(CancellationToken ct) => ct.ThrowIfCancellationRequested();
    public void Dispose() { }
}

sealed class FixtureRegistration : IInstallRegistration
{
    internal const string Failure = "fixture registration failure after switch";
    internal string? Version { get; private set; }
    internal bool FailNextInstall { get; set; }
    public RegistrationSnapshot Capture()
    {
        var values = Enumerable.Repeat(new SavedValue(RegistryValueKind.Unknown, null), 12).ToArray();
        if (Version is { } version)
            values[0] = new(RegistryValueKind.String, JsonSerializer.SerializeToElement(version, SetupJsonContext.Default.String));
        return new(null, null, values);
    }
    public void Install(string version)
    {
        Version = version;
        if (!FailNextInstall) return;
        FailNextInstall = false;
        throw new IOException(Failure);
    }
    public void Uninstall() => Version = null;
    public void Restore(RegistrationSnapshot snapshot) => Version = snapshot.Values[0].Value?.GetString();
}
