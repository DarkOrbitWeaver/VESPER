using System.Text.Json;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class NativeMediaPlanJsonTests
{
    // The old reflection serializer is deliberately used as the compatibility oracle.
    // Saved plan fingerprints must not change solely because the serialization backend changes.
    [Fact]
    public void DashAndMergePlans_PreserveLegacyBytesAndRoundTrip()
    {
        var dash = new DashDownloadPlan
        {
            RepresentationId = "video-720",
            Provider = "sample",
            MediaId = "episode-01",
            Initialization = new DashFragment("https://cdn.example.com/init.mp4", 0, 2048),
            Fragments = [new DashFragment("https://cdn.example.com/seg.m4s", 2048, 4096, 3.5, 0)],
            RequireAudio = false,
            RequireVideo = true,
            ClipRange = new MediaTimeRange(0, 3.5)
        };
        var metadata = new MediaMergeMetadata
        {
            Title = "Forest & café",
            Duration = TimeSpan.FromSeconds(30),
            Chapters = [new MediaMergeChapter("Opening", TimeSpan.Zero, TimeSpan.FromSeconds(5))]
        };
        var source = new MergeMediaSource("dash", Dash: dash);
        var merge = new MediaMergePlan
        {
            Version = 2,
            Provider = "sample",
            MediaId = "episode-01",
            OutputContainer = "mp4",
            Tracks =
            [
                new MergeTrack("video", "video-720", "https://cdn.example.com/manifest.mpd", 0, "mp4",
                    Codec: "h264", Source: source),
                new MergeTrack("audio", "audio-128", "https://cdn.example.com/audio.m4a", 8192, "m4a",
                    Codec: "aac", ResourceETag: "\"fixture\"", ResourceUrlSha256: new string('A', 64))
            ],
            RequireVideo = true,
            ExpectedPlaybackMs = 30000,
            Metadata = metadata,
            ClipRange = new MediaTimeRange(0, 3.5),
            Subtitles = [new MergeSubtitle("https://cdn.example.com/sub.vtt?key=value", "vtt", "en", "English")]
        };

        string legacyDash = JsonSerializer.Serialize(dash);
        string legacyMerge = JsonSerializer.Serialize(merge);
        Assert.Equal(legacyDash, dash.ToJson());
        Assert.Equal(legacyMerge, merge.ToJson());
        Assert.Equal(legacyDash, JsonSerializer.Deserialize(legacyDash, MediaPlanJson.Read12.DashDownloadPlan)!.ToJson());
        Assert.Equal(legacyMerge, JsonSerializer.Deserialize(legacyMerge, MediaPlanJson.Read12.MediaMergePlan)!.ToJson());
        Assert.Equal(JsonSerializer.Serialize(metadata), JsonSerializer.Serialize(metadata, MediaPlanJson.Default.MediaMergeMetadata));
        Assert.Equal(JsonSerializer.Serialize(source), JsonSerializer.Serialize(source, MediaPlanJson.Default.MergeMediaSource));
        string[] subtitle = ["vtt", "en", "English"];
        Assert.Equal(JsonSerializer.Serialize(subtitle), JsonSerializer.Serialize(subtitle, MediaPlanJson.Default.StringArray));
    }

    [Fact]
    public void SparseLegacyMetadata_PreservesDefaultsAndRejectsExplicitNullChapters()
    {
        const string sparse = "{\"Title\":\"Song One\",\"Artist\":\"Fixture Band\",\"Album\":\"Fixture Album\"}";
        var legacy = JsonSerializer.Deserialize<MediaMergeMetadata>(sparse)!;
        var generated = JsonSerializer.Deserialize(sparse, MediaPlanJson.Read8.MediaMergeMetadata)!;
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(generated));
        Assert.True(MediaMergePlan.TryParseMetadata(sparse, out _));
        Assert.False(MediaMergePlan.TryParseMetadata("{\"Title\":\"Song One\",\"Chapters\":null}", out _));
    }

    [Fact]
    public void SubtitlePlan_PreservesLegacyShapeAndReadLimits()
    {
        var subtitle = new HlsWebVttPlan { OutputFormat = "srt" };
        Assert.Equal(JsonSerializer.Serialize(new { Version = 1, Type = "hls-webvtt", OutputFormat = "srt" }), subtitle.ToJson());
        Assert.True(HlsWebVttPlan.TryParse(subtitle.ToJson(), out var parsed));
        Assert.Equal(subtitle, parsed);
        Assert.Equal(8, MediaPlanJson.Read8.Options.MaxDepth);
        Assert.Equal(12, MediaPlanJson.Read12.Options.MaxDepth);
    }
}