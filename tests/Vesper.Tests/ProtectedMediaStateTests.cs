using System.Security.Cryptography;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows current-user DPAPI; not executable on Linux."; }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) Skip = "Requires Windows current-user DPAPI; not executable on Linux."; }
}

public sealed class ProtectedMediaStateTests
{
    [Fact]
    public void LegacyPlaintext_RemainsReadableWithoutRewritingIt()
    {
        Assert.Null(ProtectedMediaState.Unprotect(null));
        Assert.Equal("https://example.com/media?token=legacy", ProtectedMediaState.Unprotect("https://example.com/media?token=legacy"));
    }

    [WindowsFact]
    public void DpapiRoundTrip_DoesNotPersistTheSignedUrlInPlaintext()
    {
        const string value = "{\"Url\":\"https://example.com/stream?token=private\"}";
        string ciphertext = ProtectedMediaState.Protect(value)!;
        Assert.StartsWith("vesper-dpapi:1:", ciphertext);
        Assert.DoesNotContain("token", ciphertext);
        Assert.Equal(value, ProtectedMediaState.Unprotect(ciphertext));
        Assert.Same(ciphertext, ProtectedMediaState.Protect(value));
    }

    [WindowsFact]
    public void Repeated_job_saves_reuse_unchanged_protected_strings()
    {
        string root = Directory.CreateTempSubdirectory("vesper-dpapi-save-").FullName;
        try
        {
            using var store = JobStore.Open(Path.Combine(root, "store.db"));
            var job = new DownloadJob
            {
                Kind = JobKind.Merge,
                SourceUrl = "https://example.test/video?signature=test",
                PreviousUrls = "https://example.test/previous?signature=test",
                Referer = "https://example.test/ref",
                MediaState = "{\"cursor\":0}",
                MediaPlanJson = "{\"plan\":1}",
                MediaMetadataJson = "{\"metadata\":1}",
                OriginalPageUrl = "https://example.test/page",
                MediaThumbnailUrl = "https://example.test/thumbnail"
            };
            for (int i = 0; i < 6; i++) store.Save(job);
            for (int i = 1; i <= 5; i++)
            {
                job.MediaState = "{\"cursor\":" + i + "}";
                store.Save(job);
            }
            DownloadJob loaded = Assert.Single(store.LoadAll());
            Assert.Equal(job.SourceUrl, loaded.SourceUrl);
            Assert.Equal(job.PreviousUrls, loaded.PreviousUrls);
            Assert.Equal(job.Referer, loaded.Referer);
            Assert.Equal(job.MediaState, loaded.MediaState);
            Assert.Equal(job.MediaPlanJson, loaded.MediaPlanJson);
            Assert.Equal(job.MediaMetadataJson, loaded.MediaMetadataJson);
            Assert.Equal(job.OriginalPageUrl, loaded.OriginalPageUrl);
            Assert.Equal(job.MediaThumbnailUrl, loaded.MediaThumbnailUrl);
        }
        finally { Directory.Delete(root, true); }
    }

    [WindowsFact]
    public void MalformedProtectedState_FailsWithoutAnyPlaintextFallback()
    {
        Assert.Throws<CryptographicException>(() => ProtectedMediaState.Unprotect("vesper-dpapi:1:not valid base64!"));
    }
}
