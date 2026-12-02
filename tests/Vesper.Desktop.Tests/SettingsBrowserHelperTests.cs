using VESPER;

namespace Vesper.Desktop.Tests;

public sealed class SettingsBrowserHelperTests
{
    private static readonly string ManifestPath = Path.Combine(Path.GetTempPath(), "vesper-registry-fixture", "com.vesper.downloader.json");
    private static readonly string CurrentHost = Path.Combine(Path.GetTempPath(), "vesper-registry-fixture", "vesper-host");

    [Fact]
    public void MissingRegistrationCanConnect()
    {
        Assert.Equal(NativeHostRegistrationStatus.NotRegistered,
            GetStatus([null, null, null], null));
    }

    [Fact]
    public void ValidRegistrationRequiresAllThreeBrowsers()
    {
        string manifest = NativeHostRegistration.Manifest(CurrentHost);
        Assert.Equal(NativeHostRegistrationStatus.Registered,
            GetStatus([ManifestPath, ManifestPath, ManifestPath], manifest));
        Assert.Equal(NativeHostRegistrationStatus.RepairRequired,
            GetStatus([ManifestPath, null, null], manifest));
    }

    [Theory]
    [MemberData(nameof(InvalidManifests))]
    public void InvalidManifestCanBeRepaired(string? manifest) =>
        Assert.Equal(NativeHostRegistrationStatus.RepairRequired,
            GetStatus([ManifestPath, ManifestPath, ManifestPath], manifest));

    public static IEnumerable<object?[]> InvalidManifests()
    {
        string valid = NativeHostRegistration.Manifest(CurrentHost);
        yield return ["{"]; // Invalid JSON.
        yield return [valid.Replace("\"type\": \"stdio\"", "\"type\": \"other\"", StringComparison.Ordinal)];
        yield return [valid.Replace(
            $"chrome-extension://{NativeHostRegistration.ExtensionId}/", "chrome-extension://wrong/", StringComparison.Ordinal)];
        yield return [NativeHostRegistration.Manifest(Path.Combine(Path.GetTempPath(), "missing", "vesper-host"))];
    }

    [Fact]
    public void RegistrationOwnedByAnotherCopyNeedsExplicitConnect()
    {
        string otherHost = Path.Combine(Path.GetTempPath(), "other-vesper", "vesper-host");
        string manifest = NativeHostRegistration.Manifest(otherHost);
        NativeHostRegistrationStatus status = NativeHostRegistration.GetRegistrationStatus(
            [ManifestPath, ManifestPath, ManifestPath], manifest, ManifestPath, CurrentHost,
            path => string.Equals(path, otherHost, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(NativeHostRegistrationStatus.AnotherCopyRegistered, status);
    }

    [Fact]
    public void ForeignBrowserManifestIsNeverTreatedAsRepairable()
    {
        string manifest = NativeHostRegistration.Manifest(CurrentHost);
        Assert.Equal(NativeHostRegistrationStatus.AnotherCopyRegistered,
            GetStatus([ManifestPath, Path.Combine(Path.GetTempPath(), "other-vesper", "host.json"), ManifestPath], manifest));
    }

    private static NativeHostRegistrationStatus GetStatus(IReadOnlyList<string?> registeredPaths, string? manifest) =>
        NativeHostRegistration.GetRegistrationStatus(
            registeredPaths, manifest, ManifestPath, CurrentHost,
            path => string.Equals(path, CurrentHost, StringComparison.OrdinalIgnoreCase));
}
