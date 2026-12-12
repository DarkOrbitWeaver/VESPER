using System.Buffers.Binary;
using System.Text;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Tests.TestSupport;
using System.Net;
using System.Net.Http.Headers;
using Xunit;

namespace Vesper.MediaResolver.Tests.DiscoveryTests;

public sealed class Mp4HeaderFactsTests
{
    public sealed class RangeQaFactAttribute : FactAttribute
    {
        public RangeQaFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VESPER_QA_ZAI_PROBE")))
                Skip = "Set VESPER_QA_ZAI_PROBE to run the public range diagnostic.";
        }
    }

    [Fact]
    public void Payload_fingerprints_use_bounded_real_mdat_prefix_not_header_or_padding()
    {
        byte[] payload = Enumerable.Range(0, 1024).Select(i => (byte)((i * 29 + i / 7) % 251)).ToArray();
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("mdat", payload));
        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload.AsSpan(0, 512))).ToLowerInvariant();
        Assert.Equal(expected, Assert.Single(Mp4HeaderFacts.PayloadFingerprints(file, file.Length)));
        Assert.Equal(expected, Assert.Single(Mp4HeaderFacts.PayloadFingerprints(file.AsSpan(0, file.Length - 400), file.Length)));
        Assert.Empty(Mp4HeaderFacts.PayloadFingerprints(file, file.Length - 1));
        byte[] padding = Box("mdat", new byte[1024]);
        Assert.Empty(Mp4HeaderFacts.PayloadFingerprints(padding, padding.Length));
        byte[] nested = Box("free", file);
        Assert.Empty(Mp4HeaderFacts.PayloadFingerprints(nested, nested.Length));
    }

    [Fact]
    public void A_web_optimised_file_reports_its_tracks_size_codecs_and_length()
    {
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 93_500),
            Track("vide", "avc1", 1280, 720), Track("soun", "mp4a", 0, 0)), Box("mdat", new byte[64]));

        DirectMediaFacts? facts = Mp4HeaderFacts.Read(file);

        Assert.NotNull(facts);
        Assert.True(facts.HasVideo);
        Assert.True(facts.HasAudio);
        Assert.Equal((1280, 720), (facts.Width, facts.Height));
        Assert.NotNull(facts.VideoCodec);
        Assert.NotNull(facts.AudioCodec);
        Assert.Equal(93.5, facts.DurationSeconds);
        Assert.False(facts.Encrypted);
    }

    [Fact]
    public void Tail_track_table_can_follow_a_second_bounded_media_box()
    {
        byte[] tail = Join(Box("mdat", new byte[60]), Box("moov", Mvhd(1000, 1000),
            Track("vide", "hvc1", 1920, 3840, Colour("nclx", 18))));

        DirectMediaFacts facts = Assert.IsType<DirectMediaFacts>(Mp4HeaderFacts.ReadTail(tail));

        Assert.Equal(HdrKind.Hlg, facts.Hdr);
        Assert.Equal(3840, facts.Height);
        Assert.Null(Mp4HeaderFacts.ReadTail(tail.AsSpan(0, 64)));
    }

    [Theory]
    [InlineData("nclx", 16, HdrKind.Hdr10)]
    [InlineData("nclx", 18, HdrKind.Hlg)]
    [InlineData("nclc", 18, HdrKind.Hlg)]
    [InlineData("nclx", 1, null)]
    public void Explicit_mp4_colour_transfer_reports_only_confirmed_dynamic_range(string colourType, int transfer, HdrKind? expected)
    {
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 1000),
            Track("vide", "hvc1", 1920, 3840, Colour(colourType, transfer))));

        DirectMediaFacts facts = Assert.IsType<DirectMediaFacts>(Mp4HeaderFacts.Read(file));

        Assert.Equal(expected, facts.Hdr);
        Assert.Equal("h265", facts.VideoCodec);
    }

    [Theory]
    [InlineData(true, false, StreamContent.VideoOnly)]
    [InlineData(false, true, StreamContent.AudioOnly)]
    [InlineData(true, true, StreamContent.VideoAndAudio)]
    public async Task Bare_hls_manifest_checks_initialization_track_layout(bool video, bool audio, StreamContent expected)
    {
        var tracks = new List<byte[]> { Mvhd(1000, 0), Box("mvex") };
        if (video) tracks.Add(Track("vide", "avc1", 1280, 720, Colour("nclx", 18)));
        if (audio) tracks.Add(Track("soun", "mp4a", 0, 0));
        byte[] init = Join(Box("ftyp", Ascii("iso5")), Box("moov", tracks.ToArray()));
        var options = new ResolverOptions();
        using var client = new SecureHttpClient(options, new RangeFixture(init, "ignored-range"));
        var resolver = new Vesper.MediaResolver.Protocols.ManifestResolver(client, options);
        var result = await resolver.ResolveTextAsync("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:6\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:6,\nseg.m4s\n#EXT-X-ENDLIST\n",
            new Uri("https://cdn.example.com/stream.m3u8"), MediaRequestContext.Empty, CancellationToken.None);
        var rep = Assert.Single(result.Representations);
        Assert.Equal(expected, rep.Content);
        Assert.False(rep.AudioUnverified);
        Assert.Equal(video ? HdrKind.Hlg : HdrKind.Sdr, rep.Hdr);
    }

    [Theory]
    [InlineData("mp4a.40.2", true, false, StreamContent.VideoOnly)]
    [InlineData("avc1.4d401f", false, true, StreamContent.AudioOnly)]
    [InlineData("mp4a.40.2", true, true, StreamContent.VideoAndAudio)]
    public async Task Master_hls_probed_variant_uses_initialization_not_misleading_codecs(string declared, bool video, bool audio, StreamContent expected)
    {
        var tracks = new List<byte[]> { Mvhd(1000, 0), Box("mvex") };
        if (video) tracks.Add(Track("vide", "avc1", 1280, 720));
        if (audio) tracks.Add(Track("soun", "mp4a", 0, 0));
        byte[] init = Join(Box("ftyp", Ascii("iso5")), Box("moov", tracks.ToArray()));
        const string variant = "https://cdn.example.com/variant.m3u8";
        const string initUrl = "https://cdn.example.com/init.mp4";
        const string vod = "#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:6,\nseg.m4s\n#EXT-X-ENDLIST\n";
        var handler = new FakeHttpHandler().Add(variant, vod, "application/vnd.apple.mpegurl").AddBinary(initUrl, init);
        var options = new ResolverOptions();
        using var client = new SecureHttpClient(options, handler);
        var resolver = new Vesper.MediaResolver.Protocols.ManifestResolver(client, options);
        var result = await resolver.ResolveTextAsync("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,CODECS=\"" + declared + "\"\nvariant.m3u8\n",
            new Uri("https://cdn.example.com/master.m3u8"), MediaRequestContext.Empty, CancellationToken.None);
        var rep = Assert.Single(result.Representations);
        Assert.Equal(expected, rep.Content);
        Assert.False(rep.AudioUnverified);
        Assert.Equal(video, rep.HasVideo);
        Assert.Equal(audio, rep.HasAudio);
        Assert.False(rep.StandaloneVideo); // a video-only rendition is not automatically a complete program
        Assert.InRange(handler.Count(initUrl), 1, 2);
    }

    [Theory]
    [InlineData(401, MediaErrorCode.LoginRequired)]
    [InlineData(403, MediaErrorCode.AuthorizationRequired)]
    [InlineData(429, MediaErrorCode.RateLimited)]
    [InlineData(451, MediaErrorCode.RegionRestricted)]
    public async Task Hls_initialization_refusals_are_terminal(int status, MediaErrorCode expected)
    {
        const string variant = "https://cdn.example.com/variant.m3u8";
        const string init = "https://cdn.example.com/init.mp4";
        const string vod = "#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:6,\nseg.m4s\n#EXT-X-ENDLIST\n";
        var handler = new FakeHttpHandler().Add(variant, vod, "application/vnd.apple.mpegurl").Add(init, "refused", status: status);
        var options = new ResolverOptions();
        using var client = new SecureHttpClient(options, handler);
        var resolver = new Vesper.MediaResolver.Protocols.ManifestResolver(client, options);
        var error = await Assert.ThrowsAsync<MediaResolverException>(() => resolver.ResolveTextAsync(
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,CODECS=\"mp4a.40.2\"\nvariant.m3u8\n",
            new Uri("https://cdn.example.com/master.m3u8"), MediaRequestContext.Empty, CancellationToken.None));
        Assert.Equal(expected, error.Error.Code);
        Assert.Equal(1, handler.Count(init));
    }

    [Fact]
    public async Task Changing_hls_initialization_does_not_prove_one_track_layout()
    {
        const string variant = "https://cdn.example.com/variant.m3u8";
        const string vod = "#EXTM3U\n#EXT-X-MAP:URI=\"init1.mp4\"\n#EXTINF:6,\na.m4s\n#EXT-X-MAP:URI=\"init2.mp4\"\n#EXTINF:6,\nb.m4s\n#EXT-X-ENDLIST\n";
        var handler = new FakeHttpHandler().Add(variant, vod, "application/vnd.apple.mpegurl");
        var options = new ResolverOptions();
        using var client = new SecureHttpClient(options, handler);
        var result = await new Vesper.MediaResolver.Protocols.ManifestResolver(client, options).ResolveTextAsync(
            "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,CODECS=\"mp4a.40.2\"\nvariant.m3u8\n",
            new Uri("https://cdn.example.com/master.m3u8"), MediaRequestContext.Empty, CancellationToken.None);
        Assert.Equal(StreamContent.AudioOnly, Assert.Single(result.Representations).Content);
        Assert.Equal(0, handler.Count("init1.mp4"));
    }

    [Fact]
    public void A_video_track_alone_is_reported_as_silent_instead_of_assumed_to_have_sound()
    {
        byte[] file = Join(Box("ftyp", Ascii("iso5")), Box("moov", Mvhd(1000, 0), Track("vide", "avc1", 720, 1280)));

        DirectMediaFacts? facts = Mp4HeaderFacts.Read(file);

        Assert.NotNull(facts);
        Assert.True(facts.HasVideo);
        Assert.False(facts.HasAudio);
        Assert.Null(facts.DurationSeconds);
    }

    [Fact]
    public void An_encrypted_sample_entry_is_reported()
    {
        byte[] file = Join(Box("ftyp", Ascii("iso6")), Box("moov", Mvhd(1000, 5000), Track("vide", "encv", 1920, 1080)));

        Assert.True(Mp4HeaderFacts.Read(file)!.Encrypted);
    }

    [Fact]
    public void A_track_table_outside_the_bytes_read_leaves_everything_unknown()
    {
        byte[] whole = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 5000), Track("vide", "avc1", 640, 360)));
        byte[] moovAtEnd = Join(Box("ftyp", Ascii("isom")), Box("mdat", new byte[256]));

        Assert.Null(Mp4HeaderFacts.Read(whole.AsSpan(0, whole.Length - 10)));
        Assert.Null(Mp4HeaderFacts.Read(moovAtEnd));
        Assert.Null(Mp4HeaderFacts.Read(Encoding.ASCII.GetBytes("<!doctype html><html>not a video</html>")));
        Assert.Null(Mp4HeaderFacts.Read(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void A_box_that_claims_more_bytes_than_exist_is_not_followed()
    {
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 5000), Track("vide", "avc1", 640, 360)));
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(12), uint.MaxValue);

        Assert.Null(Mp4HeaderFacts.Read(file));
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("wrong-tag", false)]
    [InlineData("wrong-size", false)]
    [InlineData("ignored-range", false)]
    [InlineData("init-only", false)]
    [InlineData("tail-muxed", true)]
    [InlineData("tail-silent", true)]
    [InlineData("tail-changed", false)]
    [InlineData("tail-fragmented", false)]
    [InlineData("slice-lower-bound", true)]
    [InlineData("slice-outside-extent", false)]
    [InlineData("binary-mp4", true)]
    [InlineData("binary-tail", true)]
    [InlineData("binary-html", false)]
    [InlineData("binary-type-changed", false)]
    [InlineData("hlg", true)]
    [InlineData("no-tag", true)]
    [InlineData("no-tag-tail", true)]
    [InlineData("no-tag-conflict", false)]
    [InlineData("no-tag-changed", false)]
    [InlineData("no-tag-over-budget", false)]
    [InlineData("no-tag-large", true)]
    [InlineData("no-tag-large-tail", true)]
    public async Task Observed_partial_response_requires_the_same_complete_muxed_representation(string mode, bool success)
    {
        const string url = "https://cdn.example.com/opaque";
        const string page = "https://video.example.com/watch";
        bool tail = mode.StartsWith("tail-", StringComparison.Ordinal) || mode == "binary-tail" || mode is "no-tag-tail" or "no-tag-changed" or "no-tag-large-tail";
        bool binary = mode.StartsWith("binary-", StringComparison.Ordinal);
        byte[] moov = Box("moov", Mvhd(1000, mode == "init-only" ? 0u : 15_000u),
            Track("vide", mode == "tail-muxed" ? "hvc1" : "avc1", 1280, 720,
                mode == "hlg" ? Colour("nclx", 18) : null),
            mode == "tail-silent" ? [] : Track("soun", "mp4a", 0, 0),
            mode == "tail-fragmented" ? Box("mvex") : []);
        byte[] file = tail ? Join(Box("ftyp", Ascii("isom")), Box("mdat", new byte[mode == "no-tag-large-tail" ? 9 * 1024 * 1024 : 300_000]), moov)
            : Join(Box("ftyp", Ascii("isom")), moov, Box("mdat", new byte[64]));
        if (mode == "binary-html") file = System.Text.Encoding.UTF8.GetBytes("<html>Not media</html>");
        if (mode == "no-tag-large") file = Join(file, Box("free", new byte[9 * 1024 * 1024]));
        bool slice = mode.StartsWith("slice-", StringComparison.Ordinal);
        using var resolver = new DefaultMediaResolver(handler: new RangeFixture(file, mode));
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserSource = true },
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Candidates = [new BrowserMediaCandidate { Url = url, Kind = "direct", MimeType = binary ? "application/octet-stream" : "video/mp4",
                    ObservedLength = slice ? null : mode == "no-tag-over-budget" ? 65 * 1024 * 1024 : file.Length + (mode == "wrong-size" ? 1 : 0),
                    ObservedMinimumLength = slice ? file.Length + (mode == "slice-outside-extent" ? 1 : -1) : null,
                    ObservedETag = mode.StartsWith("no-tag", StringComparison.Ordinal) && mode != "no-tag-conflict" ? null : "\"original\"" }]
            }
        }, CancellationToken.None);
        Assert.Equal(success, result.IsSuccess);
        if (!success) return;
        var rep = Assert.Single(result.Item!.Representations);
        Assert.True(rep.BrowserRangeVerified);
        if (mode.StartsWith("no-tag", StringComparison.Ordinal))
        {
            Assert.Null(rep.ResourceETag);
            Assert.Equal("sha256-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)), rep.ContentIdentity);
        }
        else Assert.Equal("\"original\"", rep.ResourceETag);
        Assert.Equal(file.Length, rep.FileSize);
        Assert.True(rep.HasVideo);
        Assert.Equal(mode != "tail-silent", rep.HasAudio);
        Assert.Equal(mode == "tail-silent", rep.StandaloneVideo);
        Assert.Equal(mode == "hlg" ? HdrKind.Hlg : HdrKind.Sdr, rep.Hdr);
    }

    [RangeQaFact]
    public async Task OptInPublicBlogRangeDiagnostic()
    {
        string? path = Environment.GetEnvironmentVariable("VESPER_QA_ZAI_PROBE");
        Assert.False(string.IsNullOrWhiteSpace(path));
        foreach (string line in File.ReadLines(path))
        {
            using var json = System.Text.Json.JsonDocument.Parse(line);
            var root = json.RootElement;
            var url = new Uri(root.GetProperty("url").GetString()!);
            var length = root.GetProperty("total").GetInt64();
            string tag = root.GetProperty("etag").GetString()!;
            var options = new ResolverOptions();
            using var http = new SecureHttpClient(options);
            var context = new MediaRequestContext { Referer = "https://z.ai/blog/glm-5.4" };
            var probe = await http.ProbeGetAsync(url, context, CancellationToken.None);
            byte[]? prefix = await http.ReadStartAsync(url, context, probe, 256 * 1024, CancellationToken.None);
            long? offset = prefix is null ? null : Mp4HeaderFacts.TailOffset(prefix, length, 256 * 1024);
            byte[]? suffix = offset is long at ? await http.ReadBoundedRangeAsync(url, context, probe, at, 256 * 1024, CancellationToken.None) : null;
            var facts = prefix is null ? null : Mp4HeaderFacts.Read(prefix);
            facts ??= suffix is null ? null : Mp4HeaderFacts.ReadTail(suffix);
            var processor = new CandidateProcessor(http, new Vesper.MediaResolver.Protocols.ManifestResolver(http, options), options);
            var outcome = await processor.ProcessAsync([new MediaCandidate(url, CandidateKind.Direct, "video/mp4", ObservedLength: length, ObservedETag: tag)], context, CancellationToken.None);
            Console.WriteLine($"QA {root.GetProperty("index")}: {probe.StatusCode}, length={probe.ContentLength == length}, tag={probe.StrongETag == tag}, prefix={prefix?.Length}, tailOffset={offset}, tail={suffix?.Length}, facts={facts}, reps={outcome.Representations.Count}, problems={string.Join("; ", outcome.Problems.Select(p => p.ToString()))}");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetaGroupChecksBothTrackTablesAndRejectsPartialGroup(bool changedAudio)
    {
        const string page = "https://www.instagram.com/reels/fixture/";
        string efg = Uri.EscapeDataString(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"xpv_asset_id\":1234567890123456789}")));
        string video = "https://video.fbcdn.net/video.mp4?efg=" + efg;
        string audio = "https://video.fbcdn.net/audio.mp4?efg=" + efg;
        byte[] VideoFile(string role, string codec, uint width, uint height) =>
            Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 15000), Track(role, codec, width, height)), Box("mdat", new byte[64]));
        byte[] v = VideoFile("vide", "avc1", 1280, 720);
        byte[] a = VideoFile("soun", "mp4a", 0, 0);
        using var resolver = new DefaultMediaResolver(handler: new RangeFixture(v, "matching", a));
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserAssetGroup = true },
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Candidates = [
                    new BrowserMediaCandidate { Url = video, Kind = "direct", MimeType = "video/mp4", ObservedLength = v.Length, ObservedETag = "\"original\"" },
                    new BrowserMediaCandidate { Url = audio, Kind = "direct", MimeType = "video/mp4", ObservedLength = a.Length, ObservedETag = changedAudio ? "\"wrong\"" : "\"original\"" }]
            }
        }, CancellationToken.None);
        Assert.Equal(!changedAudio, result.IsSuccess);
        if (!changedAudio)
        {
            Assert.Equal(2, result.Item!.Representations.Count);
            Assert.Contains(result.Item.Representations, rep => rep.HasVideo && !rep.HasAudio && rep.BrowserRangeVerified && !rep.StandaloneVideo);
            Assert.Contains(result.Item.Representations, rep => !rep.HasVideo && rep.HasAudio && rep.BrowserRangeVerified);
        }
    }

    [Theory]
    [InlineData(15, true, 2)]
    [InlineData(61, false, 1)]
    public async Task Wrong_playback_duration_avoids_expensive_whole_object_proof(double duration, bool success, int requests)
    {
        const string url = "https://cdn.example.com/opaque";
        const string page = "https://video.example.com/watch";
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 15000),
            Track("vide", "avc1", 1280, 720), Track("soun", "mp4a", 0, 0)), Box("mdat", new byte[9 * 1024 * 1024]));
        using var handler = new RangeFixture(file, "no-tag");
        using var resolver = new DefaultMediaResolver(handler: handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserSource = true, ExpectedPlaybackDuration = duration },
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Candidates = [new BrowserMediaCandidate { Url = url, Kind = "direct", MimeType = "video/mp4", ObservedLength = file.Length }]
            }
        }, CancellationToken.None);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(requests, handler.Requests);
    }

    [Fact]
    public async Task Large_fragmented_range_proof_samples_later_boxes_without_another_request()
    {
        const string url = "https://cdn.example.com/opaque";
        const string page = "https://video.example.com/watch";
        byte[] payload(int seed, int size)
        {
            var bytes = new byte[size];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }
        byte[] first = payload(1, 9 * 1024 * 1024);
        byte[] second = payload(2, 4096);
        byte[] third = payload(3, 4096);
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 15000),
            Track("vide", "avc1", 1280, 720)), Box("moof"), Box("mdat", first),
            Box("moof"), Box("mdat", second), Box("moof"), Box("mdat", third));
        using var handler = new RangeFixture(file, "no-tag");
        using var resolver = new DefaultMediaResolver(handler: handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { ExactBrowserSource = true, ExpectedPlaybackDuration = 15 },
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Candidates = [new BrowserMediaCandidate { Url = url, Kind = "direct", MimeType = "video/mp4", ObservedLength = file.Length }]
            }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess);
        var rep = Assert.Single(result.Item!.Representations);
        Assert.Equal(2, handler.Requests);
        Assert.Equal("sha256-v1:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)), rep.ContentIdentity);
        Assert.Equal(new[] { first, second, third }.Select(bytes =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(0, 512))).ToLowerInvariant()),
            rep.PlaybackPayloadFingerprints);
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("tail-changed", false)]
    public async Task Strong_validator_samples_large_fragmented_media_without_reading_its_body(string mode, bool matches)
    {
        const string page = "https://video.example.com/watch";
        const string url = "https://cdn.example.com/large.mp4";
        byte[] first = new byte[70 * 1024 * 1024];
        byte[] second = new byte[4096], third = new byte[4096];
        new Random(7).NextBytes(first.AsSpan(0, 512));
        new Random(8).NextBytes(second);
        new Random(9).NextBytes(third);
        byte[] file = Join(Box("ftyp", Ascii("isom")), Box("moov", Mvhd(1000, 3600000),
            Track("vide", "avc1", 1280, 720)), Box("moof"), Box("mdat", first),
            Box("moof"), Box("mdat", second), Box("moof"), Box("mdat", third));
        using var handler = new RangeFixture(file, mode);
        using var resolver = new DefaultMediaResolver(handler: handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page),
            Options = new DiscoveryOptions { ExactBrowserSource = true, CollectPlaybackSamples = true },
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Candidates = [new BrowserMediaCandidate { Url = url, Kind = "direct", MimeType = "video/mp4",
                    ObservedLength = file.Length, ObservedETag = "\"original\"" }]
            }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess);
        var rep = Assert.Single(result.Item!.Representations);
        Assert.Equal(file.Length, rep.FileSize);
        Assert.InRange(handler.Requests, 2, 5);
        Assert.InRange(handler.BytesServed, 1, 320 * 1024);
        if (matches)
            Assert.Equal(new[] { first, second, third }.Select(bytes =>
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(0, 512))).ToLowerInvariant()),
                rep.PlaybackPayloadFingerprints);
        else Assert.Empty(rep.PlaybackPayloadFingerprints);
    }

    private sealed class RangeFixture(byte[] primary, string mode, byte[]? audio = null) : HttpMessageHandler
    {
        private int _requests;
        private long _bytesServed;
        public long BytesServed => Interlocked.Read(ref _bytesServed);
        public int Requests => Volatile.Read(ref _requests);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            byte[] bytes = audio is not null && request.RequestUri?.AbsolutePath == "/audio.mp4" ? audio : primary;
            var range = request.Headers.Range?.Ranges.Single();
            int start = (int)(range?.From ?? 0);
            int end = (int)Math.Min(range?.To ?? bytes.Length - 1, bytes.Length - 1);
            bool partial = mode != "ignored-range" && range is not null;
            Interlocked.Add(ref _bytesServed, partial ? end - start + 1 : bytes.Length);
            var result = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(partial ? bytes[start..(end + 1)] : bytes)
            };
            result.Content.Headers.ContentType = new MediaTypeHeaderValue(mode.StartsWith("binary-", StringComparison.Ordinal) && mode != "binary-type-changed" ? "application/octet-stream" : "video/mp4");
            if (partial) result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, mode == "no-tag-over-budget" ? 65 * 1024 * 1024 : bytes.Length);
            if (!mode.StartsWith("no-tag", StringComparison.Ordinal))
                result.Headers.ETag = new EntityTagHeaderValue(mode == "wrong-tag" || mode == "tail-changed" && start > 0 ? "\"changed\"" : "\"original\"");
            if (mode == "no-tag-changed" && range?.To == bytes.Length - 1)
            {
                byte[] changed = bytes.ToArray();
                changed[12] ^= 1;
                result.Content = new ByteArrayContent(changed);
                result.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                result.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, bytes.Length);
            }
            return Task.FromResult(result);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TikTokFirstFormatRequiresVerifiedCompleteAvAndNeverPoisonsFullLookup(bool hasAudio)
    {
        const string page = "https://www.tiktok.com/@fixtureuser/video/7234567890123456789";
        const string play = "https://v16.tiktokcdn.com/first.mp4";
        const string alternate = "https://v16.tiktokcdn.com/other.mp4";
        string html = """
            <script id="__UNIVERSAL_DATA_FOR_REHYDRATION__">{"__DEFAULT_SCOPE__":{"webapp.video-detail":{"statusCode":0,"itemInfo":{"itemStruct":{"id":"7234567890123456789","desc":"Fixture","video":{"duration":9,"playAddr":"PLAY","bitrateInfo":[{"GearName":"hd","CodecType":"h264","PlayAddr":{"UrlList":["ALTERNATE"]}}]}}}}}}</script>
            """.Replace("PLAY", play).Replace("ALTERNATE", alternate);
        byte[] Bytes(uint height, bool audio) => Join(Box("ftyp", Ascii("isom")),
            audio ? Box("moov", Mvhd(1000, 9000), Track("vide", "avc1", 720, height), Track("soun", "mp4a", 0, 0))
                : Box("moov", Mvhd(1000, 9000), Track("vide", "avc1", 720, height)), Box("mdat", new byte[4096]));
        var h = new FakeHttpHandler().Add(page, html)
            .AddBinary(play, Bytes(1280, hasAudio), "video/mp4")
            .AddBinary(alternate, Bytes(1920, true), "video/mp4");
        using var resolver = T.Resolver(h);
        async Task<MediaDiscoveryResult> Resolve(bool first) => await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page), Options = new DiscoveryOptions { CollectionIntent = CollectionIntent.ItemOnly, FirstVerifiedFormat = first }
        }, CancellationToken.None);
        var preview = await Resolve(true);
        Assert.True(preview.IsSuccess, preview.Error?.Diagnostic);
        Assert.Equal(hasAudio, preview.Item!.HasMoreUnverifiedFormats);
        Assert.Equal(hasAudio ? DiscoveryStatus.Partial : DiscoveryStatus.Success, preview.Status);
        Assert.Equal(hasAudio ? 0 : 1, h.Count(alternate));
        if (hasAudio)
        {
            var rep = Assert.Single(preview.Item.Representations);
            Assert.Equal(1280, rep.Height);
            Assert.Equal("h264", rep.VideoCodec);
            Assert.Equal("aac", rep.AudioCodec);
            Assert.False(rep.AudioUnverified);
        }
        var full = await Resolve(false);
        Assert.True(full.IsSuccess, full.Error?.Diagnostic);
        Assert.False(full.Item!.HasMoreUnverifiedFormats);
        Assert.Equal(2, full.Item.Representations.Count);
        Assert.Equal(hasAudio ? 1 : 2, h.Count(alternate));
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

    private static byte[] Track(string handler, string format, uint width, uint height, byte[]? sampleChildren = null)
    {
        byte[] tkhd = new byte[84];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(76), width << 16);
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(80), height << 16);
        byte[] hdlr = new byte[25];
        Ascii(handler).CopyTo(hdlr, 8);
        byte[] sampleEntry = new byte[86 + (sampleChildren?.Length ?? 0)];
        BinaryPrimitives.WriteUInt32BigEndian(sampleEntry, (uint)sampleEntry.Length);
        Ascii(format).CopyTo(sampleEntry, 4);
        sampleChildren?.CopyTo(sampleEntry, 86);
        byte[] stsd = new byte[8 + sampleEntry.Length];
        BinaryPrimitives.WriteUInt32BigEndian(stsd.AsSpan(4), 1);
        sampleEntry.CopyTo(stsd, 8);
        return Box("trak", Box("tkhd", tkhd),
            Box("mdia", Box("hdlr", hdlr), Box("minf", Box("stbl", Box("stsd", stsd)))));
    }

    private static byte[] Colour(string type, int transfer)
    {
        byte[] body = new byte[type == "nclx" ? 11 : 10];
        Ascii(type).CopyTo(body, 0);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(4), 9); // BT.2020 primaries
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(6), (ushort)transfer);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(8), 9); // BT.2020 non-constant matrix
        return Box("colr", body);
    }

    [Fact]
    public void DashOnDemandSelfInitializingFragmentedMp4WithSidxVerifiesCompleteExtentAndDuration()
    {
        byte[] sidxBody = new byte[24 + 2 * 12];
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(8), 1000); // timescale = 1000
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(16), 0);   // first_offset = 0
        BinaryPrimitives.WriteUInt16BigEndian(sidxBody.AsSpan(22), 2);   // reference_count = 2
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(24), 500); // subsegment 1 bytes
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(28), 3000);// subsegment 1 duration (3.0s)
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(36), 700); // subsegment 2 bytes
        BinaryPrimitives.WriteUInt32BigEndian(sidxBody.AsSpan(40), 4500);// subsegment 2 duration (4.5s)

        byte[] header = Join(
            Box("ftyp", Ascii("dash")),
            Box("moov", Mvhd(1000, 0), Box("mvex"), Track("vide", "avc1", 1080, 1920)),
            Box("sidx", sidxBody),
            Box("moof", new byte[16]));

        long exactResourceLength = header.Length - 24 + 1200; // boxEnd(sidx) + 500 + 700
        DirectMediaFacts? verified = Mp4HeaderFacts.Read(header, exactResourceLength);
        Assert.NotNull(verified);
        Assert.True(verified.CompleteFileCandidate);
        Assert.True(verified.Fragmented);
        Assert.Equal(7.5, verified.DurationSeconds);

        // Mismatched Content-Length or missing sidx cannot claim a complete fragmented file.
        Assert.False(Mp4HeaderFacts.Read(header, exactResourceLength + 64)!.CompleteFileCandidate);
        byte[] bareInit = Join(Box("ftyp", Ascii("dash")), Box("moov", Mvhd(1000, 0), Box("mvex"), Track("vide", "avc1", 1080, 1920)));
        Assert.False(Mp4HeaderFacts.Read(bareInit, bareInit.Length)!.CompleteFileCandidate);
    }
}
