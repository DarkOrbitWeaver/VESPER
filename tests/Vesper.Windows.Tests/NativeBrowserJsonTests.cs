using System.Text.Json;
using VESPER;
using Vesper.Engine;
using Vesper.MediaResolver.Models;

namespace Vesper.Windows.Tests;

public sealed class NativeBrowserJsonTests
{
    [Fact]
    public void HelloEnvelope_PreservesLegacyWireBytes()
    {
        string[] blocked = ["blocked.example"];
        string[] proofs = ["etag", "last-modified"];
        var legacyData = new { app = "VESPER", handoff = "ask", siteRules = new { neverCaptureHosts = blocked },
            proofs, managedDownloads = true, build = "2.0.8-aaa.90" };
        var legacy = new { v = BridgeProtocol.Version, id = "startup-qa-hello", ok = true, code = "ok",
            message = "VESPER is running.", results = (BridgeResult[]?)null, data = legacyData, appVersion = "2.0.8" };
        var payload = BrowserReplyJson.Element(new BrowserHello("VESPER", "ask", new BrowserSiteRules(blocked),
            proofs, true, "2.0.8-aaa.90"), BrowserReplyJson.Default.BrowserHello);
        var response = BridgeResponse.Success("startup-qa-hello", "VESPER is running.", data: payload, version: "2.0.8");
        Assert.Equal(JsonSerializer.Serialize(legacy, BridgeProtocol.Json), BridgeProtocol.SerializeResponse(response));
    }

    [Fact]
    public void MediaFingerprints_PreserveLegacyBytes()
    {
        var subtitles = new[] { new SubtitleTrack(new Uri("https://cdn.example.com/s.vtt?key=1"), "en", "English", "vtt") };
        var job = new MediaDownloadChoice("https://cdn.example.com/v.mp4", "v.mp4", JobKind.Http,
            "https://example.com/watch", null, MediaPlanJson: null, SubtitleTracks: subtitles);
        var oldRecipe = new { job.Url, job.Kind, job.MediaPlanJson, job.Output, job.FormatId, job.Quality,
            job.Referer, job.UserAgent, job.MediaMetadataJson,
            Subtitles = job.SubtitleTracks?.Select(track => new { track.Url, track.Language, track.Format }) };
        var newRecipe = new BrowserDeliveryRecipe(job.Url, job.Kind, job.MediaPlanJson, job.Output, job.FormatId,
            job.Quality, job.Referer, job.UserAgent, job.MediaMetadataJson,
            subtitles.Select(track => new BrowserDeliverySubtitle(track.Url, track.Language, track.Format)).ToArray());
        Assert.Equal(JsonSerializer.Serialize(oldRecipe), JsonSerializer.Serialize(newRecipe, BrowserFingerprintJson.Default.BrowserDeliveryRecipe));
        var item = new MediaItem { SourceUrl = new Uri("https://example.com/watch"), Provider = "sample",
            AudioTracks = [new AudioTrack("a", "en", "English", true)], Subtitles = subtitles,
            Duration = TimeSpan.FromSeconds(60), IsLive = false };
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(new { item.AudioTracks, item.Subtitles, item.Duration, item.IsLive, item.Related }),
            JsonSerializer.SerializeToUtf8Bytes(new BrowserDeliveryTracks(item.AudioTracks, item.Subtitles, item.Duration, item.IsLive,
                item.Related), BrowserFingerprintJson.Default.BrowserDeliveryTracks));
    }

    [Fact]
    public void CollectionAndLiveOptions_PreserveLegacyWireFields()
    {
        const string url = "https://example.com/playlist";
        var legacy = new { title = "Playlist", provider = "fixture", hasRelatedCollection = true,
            collectionKind = "playlist", collectionUrl = url, collectionIsDynamic = false, collectionIsComplete = true };
        var collection = new BrowserCollection("Playlist", "fixture", true, "playlist", url, false, true);
        Assert.Equal(JsonSerializer.Serialize(legacy, BridgeProtocol.Json),
            JsonSerializer.Serialize(collection, BrowserReplyJson.Default.BrowserCollection));

        var data = new BrowserMediaOptionsData([], [], 0, false, [], null, "session", DateTimeOffset.UnixEpoch,
            "fingerprint", [], "track", "Live title", "fixture", null, null, null, true, null,
            [], [], null, [], [], true, "playlist", url, [], []);
        var wire = BrowserReplyJson.Element(data, BrowserReplyJson.Default.BrowserMediaOptionsData);
        Assert.True(wire.GetProperty("isLive").GetBoolean());
        Assert.True(wire.GetProperty("hasRelatedCollection").GetBoolean());
        Assert.Equal(url, wire.GetProperty("collectionUrl").GetString());
        Assert.Equal("playlist", wire.GetProperty("collectionKind").GetString());
    }
}
