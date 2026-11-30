using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

public sealed class StructuralDiscoveryTests
{
    private static readonly Uri Page = new("https://structure.example/watch/abc123");

    private static IReadOnlyList<MediaCandidate> Scan(string json)
    {
        var discovery = new PlayerConfigDiscovery();
        using var document = JsonDocument.Parse(json);
        discovery.Scan(document.RootElement, Page);
        return discovery.BestCandidates;
    }

    [Theory]
    [InlineData("browser_native_hd_url", new[] { "browser", "native", "hd", "url" })]
    [InlineData("playable_url_quality_hd", new[] { "playable", "url", "quality", "hd" })]
    [InlineData("HDSrcNoRatelimit", new[] { "hd", "src", "no", "ratelimit" })]
    [InlineData("videoUrl720p", new[] { "video", "url", "quality" })]
    [InlineData("thumbnailSrc", new[] { "thumbnail", "src" })]
    public void FieldNamesAreSegmentedIntoStructuralWords(string key, string[] expected) =>
        Assert.Equal(expected, StructuralMediaFields.Words(key));

    [Theory]
    [InlineData("loadUrl")]
    [InlineData("download_url")]
    [InlineData("headline")]
    public void RunTogetherWordsDoNotInventAdvertisingEvidence(string key) =>
        Assert.DoesNotContain("ad", StructuralMediaFields.Words(key));

    [Fact]
    public void UnfamiliarPlayerFieldSpellingsBecomeBoundedProposals()
    {
        var found = Scan("""
            {"video":{"id":"abc123","title":"Clip","width":1280,"height":720,
              "browser_native_hd_url":"https:\/\/cdn.structure.example\/v\/abc123_hd.mp4?sig=1",
              "thumbnail_url":"https://cdn.structure.example/t/abc123.jpg"}}
            """);
        MediaCandidate only = Assert.Single(found);
        Assert.Equal("https://cdn.structure.example/v/abc123_hd.mp4?sig=1", only.Url.AbsoluteUri);
        Assert.Equal(720, only.Height);
    }

    [Fact]
    public void AnExtensionlessAddressNeedsStrongStructureAndAMediaWord()
    {
        var strong = Scan("""{"video":{"width":1280,"height":720,"video_url_hd":"https://cdn.structure.example/stream/abc123?sig=1"}}""");
        Assert.Equal("video/*", Assert.Single(strong).MimeType);
        Assert.Empty(Scan("""{"misc":{"video_url_hd":"https://cdn.structure.example/stream/abc123?sig=1"}}"""));
        Assert.Empty(Scan("""{"video":{"width":1280,"height":720,"next_url":"https://cdn.structure.example/stream/abc124"}}"""));
    }

    [Fact]
    public void ShareThumbnailCaptionAndFragmentFieldsAreNeverProposed() =>
        Assert.Empty(Scan("""
            {"video":{"width":1280,"height":720,"share_url":"https://structure.example/watch/abc123.mp4",
              "poster_src":"https://cdn.structure.example/p.mp4","subtitle_url":"https://cdn.structure.example/s.vtt",
              "segment_url":"https://cdn.structure.example/seg-1.m4s","cover_image":"https://cdn.structure.example/c.jpg"}}
            """));

    [Fact]
    public void AVocabularyGroupAlwaysOutranksStructuralProposals()
    {
        var found = Scan("""
            {"player":{"videoUrl":"https://cdn.structure.example/main.mp4"},
             "extra":{"hd_src":"https://cdn.structure.example/other.mp4","width":640,"height":360}}
            """);
        Assert.Equal("https://cdn.structure.example/main.mp4", Assert.Single(found).Url.AbsoluteUri);
    }

    [Fact]
    public void CompetingProposalsAbstainInsteadOfGuessing() =>
        Assert.Empty(Scan("""
            {"items":[{"hd_src":"https://cdn.structure.example/a.mp4","width":640},
                      {"hd_src":"https://cdn.structure.example/b.mp4","width":640}]}
            """));

    [Fact]
    public void StrongerSpellingCannotAuthorizeOneOfTwoDifferentPrograms() =>
        Assert.Empty(Scan("""
            {"items":[{"hd_src":"https://cdn.structure.example/a.mp4","width":640},
                      {"video_url_hd":"https://cdn.structure.example/b.mp4","width":640,"mime_type":"video/mp4"}]}
            """));

    [Fact]
    public void ExactProgramLookupOnlyProposesInsideTheMatchedObject()
    {
        var discovery = new PlayerConfigDiscovery("abc123");
        using var document = JsonDocument.Parse("""
            {"feed":[{"id":"zzz999","hd_src":"https://cdn.structure.example/other.mp4","width":640},
                     {"id":"abc123","hd_src":"https://cdn.structure.example/abc123.mp4","width":640}]}
            """);
        discovery.Scan(document.RootElement, Page);
        Assert.Equal("https://cdn.structure.example/abc123.mp4", Assert.Single(discovery.BestCandidates).Url.AbsoluteUri);
    }

    [Fact]
    public async Task AProposalIsPublishedOnlyAfterTheResolverVerifiesIt()
    {
        const string media = "https://cdn.structure.example/v/abc123_hd.mp4";
        var handler = new FakeHttpHandler()
            .Add(Page.AbsoluteUri, "<html><head><title>Clip</title></head><body><script type=\"application/json\">"
                + """{"video":{"id":"abc123","width":1280,"height":720,"browser_native_hd_url":"https://cdn.structure.example/v/abc123_hd.mp4"}}"""
                + "</script></body></html>")
            .AddMedia(media);
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(T.Req(Page.AbsoluteUri), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Contains(result.Item!.Representations, r => r.Url.AbsoluteUri == media);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(403, false)]
    public async Task GenericSiteRepairsOnlyTheExactProgramAfterADeadAddress(int status, bool recover)
    {
        const string old = "https://cdn.structure.example/old.mp4";
        const string current = "https://cdn.structure.example/new.mp4";
        const string other = "https://cdn.structure.example/neighbor.mp4";
        const string teaser = "https://cdn.structure.example/preview.mp4";
        var handler = new FakeHttpHandler().Add(Page.AbsoluteUri, "<script type=\"application/json\">"
            + """{"video":{"id":"abc123","videoUrl":"https://cdn.structure.example/old.mp4","mime_type":"video/mp4","width":720,"browser_native_hd_url":"https://cdn.structure.example/new.mp4","previewVideoUrl":"https://cdn.structure.example/preview.mp4"},"related":[{"id":"zzz999","videoUrl":"https://cdn.structure.example/neighbor.mp4"}]}"""
            + "</script>").Add(old, "gone", status: status).AddMedia(current).AddMedia(other).AddMedia(teaser);
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(T.Req(Page.AbsoluteUri), CancellationToken.None);
        Assert.Equal(recover, result.IsSuccess);
        Assert.Equal(1, handler.Count(Page.AbsoluteUri));
        Assert.Equal(0, handler.Count(other));
        Assert.Equal(0, handler.Count(teaser));
        if (recover)
        {
            Assert.Equal("abc123", result.Item!.VerifiedPostId);
            Assert.Equal(current, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        }
        else Assert.Equal(0, handler.Count(current));
    }

    [Fact]
    public async Task AByteRangedHlsInitializationIsVerifiedInsteadOfAssumingMuxedAudio()
    {
        byte[] init = Join(Box("ftyp", Ascii("iso5")), Box("moov", Mvhd(1000, 0), Track("vide", "avc1", 720, 1280)));
        byte[] file = Join(init, new byte[1000]);
        const string playlist = "https://cdn.structure.example/hls/video.m3u8";
        var handler = new FakeHttpHandler()
            .Add(playlist, string.Join('\n', "#EXTM3U", "#EXT-X-VERSION:7", "#EXT-X-TARGETDURATION:4", "#EXT-X-PLAYLIST-TYPE:VOD",
                $"#EXT-X-MAP:URI=\"main.mp4\",BYTERANGE=\"{init.Length}@0\"", $"#EXT-X-BYTERANGE:1000@{init.Length}",
                "#EXTINF:4,", "main.mp4", "#EXT-X-ENDLIST", ""), "application/vnd.apple.mpegurl")
            .AddBinary("https://cdn.structure.example/hls/main.mp4", file);
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(T.Req(playlist), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        MediaRepresentation rep = Assert.Single(result.Item!.Representations);
        Assert.Equal(StreamContent.VideoOnly, rep.Content);
        Assert.False(rep.AudioUnverified);
    }

    [Fact]
    public void AnInitializationWindowMustLieInsideTheProbedPrefix()
    {
        byte[] prefix = [1, 2, 3, 4, 5, 6];
        Assert.Equal(new byte[] { 3, 4 }, ManifestResolver.InitializationWindow(prefix, new ByteRange(2, 2)));
        Assert.Null(ManifestResolver.InitializationWindow(prefix, new ByteRange(4, 4)));
        Assert.Same(prefix, ManifestResolver.InitializationWindow(prefix, null));
        Assert.Null(ManifestResolver.InitializationWindow(null, new ByteRange(0, 2)));
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);
    private static byte[] Join(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
    private static byte[] Box(string type, params byte[][] body)
    {
        byte[] payload = Join(body);
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Ascii(type).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }
    private static byte[] Mvhd(uint scale, uint ticks)
    {
        byte[] body = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), scale);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), ticks);
        return Box("mvhd", body);
    }
    private static byte[] Track(string handler, string format, uint width, uint height)
    {
        byte[] tkhd = new byte[84];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(76), width << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(80), height << 16);
        byte[] hdlr = new byte[25];
        Ascii(handler).CopyTo(hdlr, 8);
        byte[] stsd = new byte[8 + 86];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(8), 86);
        Ascii(format).CopyTo(stsd, 12);
        return Box("trak", Box("tkhd", tkhd), Box("mdia", Box("hdlr", hdlr), Box("minf", Box("stbl", Box("stsd", stsd)))));
    }
}
