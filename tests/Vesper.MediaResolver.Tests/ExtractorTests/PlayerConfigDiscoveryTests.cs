using System.Text.Json;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

public class PlayerConfigDiscoveryTests
{
    private const string Page = "https://player-config.example/watch";
    private const string Target = "https://player-config.example/media-object";
    private const string Decoy = "https://player-config.example/ad.mp4";

    [Fact]
    public void SignedRulePackRejectsAnUntrustedKeyAndAnOlderVersion()
    {
        using var signer = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        using var stranger = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var store = new Vesper.MediaResolver.Rules.RulePackStore(
            pinnedPublicKeySpki: Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()));

        static string Sign(int version, System.Security.Cryptography.ECDsa key)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "vesper.extractor-pack/1", version, publishedAt = "2026-11-26", rules = Array.Empty<object>()
            });
            return JsonSerializer.Serialize(new
            {
                payloadBase64 = Convert.ToBase64String(payload),
                signatureBase64 = Convert.ToBase64String(key.SignData(payload, System.Security.Cryptography.HashAlgorithmName.SHA256))
            });
        }

        Assert.False(store.TryInstallSignedPack(Sign(3, stranger)));
        Assert.True(store.TryInstallSignedPack(Sign(3, signer)));
        Assert.False(store.TryInstallSignedPack(Sign(2, signer)));
        Assert.Equal(3, store.Current.Version);
    }

    [Fact]
    public async Task SignedRuleUpdateInvalidatesOldDiscoveryCacheAndRestrictsDeclaredCandidates()
    {
        const string page = "https://fixture-rule.example/video/123456";
        const string api = "https://fixture-rule.example/api/123456";
        const string old = "https://cdn.fixture-rule.example/old.mp4";
        const string fresh = "https://cdn.fixture-rule.example/fresh.mp4";
        const string unrelated = "https://neighbor.example/unrelated.mp4";
        using var signer = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var h = new FakeHttpHandler().Add(page, "<html><video src=\"" + unrelated + "\"></video></html>")
            .AddMedia(old).AddMedia(fresh).AddMedia(unrelated);
        using var resolver = new Vesper.MediaResolver.Core.DefaultMediaResolver(new Vesper.MediaResolver.Core.ResolverOptions
        {
            RulePackPublicKeySpki = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo()),
            CacheTtl = TimeSpan.FromMinutes(5)
        }, h);
        string Pack(int version, string field)
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema = "vesper.extractor-pack/1", version, publishedAt = "2026-12-01",
                rules = new[] { new { id = "fixture", name = "Fixture", domains = new[] { "fixture-rule.example" },
                    urlPattern = "^/video/(?<id>[0-9]+)$", apiTemplates = new[] { "https://fixture-rule.example/api/{id}" },
                    streamJsonPaths = new[] { field, "other" }, allowedCdnDomains = new[] { "cdn.fixture-rule.example" } } }
            });
            return JsonSerializer.Serialize(new { payloadBase64 = Convert.ToBase64String(payload),
                signatureBase64 = Convert.ToBase64String(signer.SignData(payload, System.Security.Cryptography.HashAlgorithmName.SHA256)) });
        }
        h.Add(api, JsonSerializer.Serialize(new { old, fresh, other = unrelated }), "application/json");
        Assert.True(resolver.RulePacks.TryInstallSignedPack(Pack(3, "old")));
        var first = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.True(first.IsSuccess, first.Error?.Diagnostic);
        Assert.Equal(old, Assert.Single(first.Item!.Representations).Url.AbsoluteUri);
        Assert.True(resolver.RulePacks.TryInstallSignedPack(Pack(4, "fresh")));
        var next = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.True(next.IsSuccess, next.Error?.Diagnostic);
        Assert.Equal(fresh, Assert.Single(next.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal(2, h.Count(api));
        Assert.Equal(0, h.Count(unrelated));
    }

    [Theory]
    [InlineData(401, MediaErrorCode.LoginRequired)]
    [InlineData(403, MediaErrorCode.AuthorizationRequired)]
    [InlineData(429, MediaErrorCode.RateLimited)]
    [InlineData(451, MediaErrorCode.RegionRestricted)]
    public async Task DeclarativeAdapterDoesNotTreatExplicitRefusalAsAMissingLayout(int status, MediaErrorCode code)
    {
        const string page = "https://streamable.com/fixture";
        const string api = "https://api.streamable.com/videos/fixture";
        const string video = "https://cdn-fixture.streamable.com/video/mp4/neighbor.mp4";
        var h = new FakeHttpHandler().Add(api, "", status: status)
            .Add(page, "<video src=\"" + video + "\"></video>").AddMedia(video);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.Equal(code, result.Error!.Code);
        Assert.Single(h.Requests);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("dead-primary", true)]
    [InlineData("wrong-record", true)]
    [InlineData("duplicate", false)]
    [InlineData("refused", false)]
    [InlineData("media-refused", false)]
    public async Task SignedExactRecordRulesRecoverOnlyFromDeclaredProgramRoutes(string mode, bool success)
    {
        const string page = "https://fixture-rule.example/watch/123456";
        const string first = "https://api.fixture-rule.example/old/123456";
        const string second = "https://api.fixture-rule.example/new/123456";
        const string dead = "https://cdn.fixture-rule.example/dead.mp4";
        const string fresh = "https://cdn.fixture-rule.example/current.mp4";
        const string neighbor = "https://cdn.fixture-rule.example/neighbor.mp4";
        using var signer = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var h = new FakeHttpHandler().Add(page, "<video src=\"" + neighbor + "\"></video>")
            .AddMedia(fresh).AddMedia(neighbor).Add(dead, "gone", status: mode == "media-refused" ? 403 : 404);
        object Record(string id, string src) => new { id, title = "Exact record", url = src };
        object[] primary = mode switch
        {
            "exact" => [Record("999999", neighbor), Record("123456", fresh)],
            "wrong-record" => [Record("999999", neighbor)],
            "duplicate" => [Record("123456", fresh), Record("123456", neighbor)],
            _ => [Record("123456", dead)]
        };
        h.Add(first, JsonSerializer.Serialize(new { items = primary }), "application/json", status: mode == "refused" ? 403 : 200);
        h.Add(second, JsonSerializer.Serialize(new { items = mode == "duplicate"
            ? new[] { Record("123456", fresh), Record("123456", neighbor) } : [Record("123456", fresh)] }), "application/json");
        using var resolver = new Vesper.MediaResolver.Core.DefaultMediaResolver(new Vesper.MediaResolver.Core.ResolverOptions
        {
            RulePackPublicKeySpki = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo())
        }, h);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "vesper.extractor-pack/1", version = 3, publishedAt = "2026-12-01",
            rules = new[] { new { id = "fixture", name = "Fixture", domains = new[] { "fixture-rule.example" },
                urlPattern = "^/watch/(?<id>[0-9]+)$", apiTemplates = new[] { "https://api.fixture-rule.example/old/{id}", "https://api.fixture-rule.example/new/{id}" },
                recordJsonPaths = new[] { "items[]" }, recordIdJsonPaths = new[] { "id" },
                titleJsonPaths = new[] { "title" }, streamJsonPaths = new[] { "url" },
                allowedCdnDomains = new[] { "cdn.fixture-rule.example" }, requireOriginHeader = true } }
        });
        Assert.True(resolver.RulePacks.TryInstallSignedPack(JsonSerializer.Serialize(new
        {
            payloadBase64 = Convert.ToBase64String(payload),
            signatureBase64 = Convert.ToBase64String(signer.SignData(payload, System.Security.Cryptography.HashAlgorithmName.SHA256))
        })));
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(0, h.Count(neighbor));
        Assert.Equal(0, h.Count(page));
        Assert.Equal(mode is "exact" or "refused" or "media-refused" ? 0 : 1, h.Count(second));
        if (success)
        {
            Assert.Equal("123456", result.Item!.VerifiedPostId);
            Assert.Equal("Exact record", result.Item.Title);
            var representation = Assert.Single(result.Item.Representations);
            Assert.Equal(fresh, representation.Url.AbsoluteUri);
            Assert.Equal("https://fixture-rule.example", representation.Context.Origin);
        }
    }

    [Fact]
    public void CdnCookiesAreBoundToHttpsOriginAndExactCaseSensitivePath()
    {
        var page = new Uri(Page);
        var context = new MediaRequestContext
        {
            CredentialOrigin = page, CredentialHosts = [page.Host],
            CookieHeader = "page=private",
            SensitiveHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer page-only" },
            HostCookies = new Dictionary<string, string> { ["https://cdn.example/assets/clip.mp4"] = "cdn=private" }
        };

        var approved = new Uri("https://cdn.example/assets/clip.mp4?range=0-500");
        Assert.Equal("cdn=private", context.CookieFor(approved));
        Assert.DoesNotContain(context.HeadersFor(approved), header => header.Key == "Authorization");
        Assert.Null(context.CookieFor(new Uri("https://cdn.example/assets/Clip.mp4")));
        Assert.Null(context.CookieFor(new Uri("https://cdn.example:444/assets/clip.mp4")));
        Assert.Null(context.CookieFor(new Uri("http://cdn.example/assets/clip.mp4")));
        Assert.Null(context.CookieFor(new Uri("https://unrelated." + page.Host + "/watch")));
    }

    public static IEnumerable<object[]> SourceListLayouts()
    {
        foreach (string player in new[] { "player", "player_config", "VIDEO_CONFIG", "playback" })
        foreach (string list in new[] { "sources", "Sources", "video_sources", "VIDEO-SOURCES" })
        foreach (string source in new[] { "src", "File", "url", "content_url" })
            yield return [player, list, source];
    }

    [Theory]
    [InlineData("https://player-config.example/watch/1234567890123456789", false)]
    [InlineData("https://www.tiktok.com/@fixture/video/1234567890123456789", true)]
    public async Task NestedAddressKnowledgeWorksWithoutTheSpecialistLayout(string page, bool specialist)
    {
        const string id = "1234567890123456789";
        var config = new { items = new[]
        {
            new { id = "9999999999999999999", video = new { duration = 61, bitrate_info = new[] { new { bitrate = 500000,
                play_addr = new { url_list = new[] { Decoy } } } } } },
            new { id, video = new { duration = 61, bitrate_info = new[] { new { bitrate = 500000,
                play_addr = new { url_list = new[] { Target } } } } } }
        }};
        // The shared scanner understands this state envelope; the TikTok adapter does not.
        string html = "<script id=\"__INITIAL_STATE__\" type=\"application/json\">" + JsonSerializer.Serialize(config) + "</script>";
        if (specialist) html += "<video src=\"" + Decoy + "\"></video>";
        var h = new FakeHttpHandler().Add(page, html, "text/html")
            .AddMedia(Target, "video/mp4", 4096).AddMedia(Decoy, "video/mp4", 4096);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(Target, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        if (specialist) Assert.Equal(id, result.Item.VerifiedPostId);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
        Assert.Single(h.Requests, request => request.Url.AbsoluteUri == page);
    }

    [Fact]
    public async Task FailedSpecialistCannotRecoverFromAnUnrelatedPageVideo()
    {
        string page = "https://www.tiktok.com/@fixture/video/1234567890123456789";
        string html = "<script id=\"__INITIAL_STATE__\" type=\"application/json\">" +
            JsonSerializer.Serialize(new { items = new[] { new { id = "9999999999999999999", video_url = Decoy } } }) +
            "</script><video src=\"" + Decoy + "\"></video>";
        var h = new FakeHttpHandler().Add(page, html, "text/html").AddMedia(Decoy, "video/mp4", 4096);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
    }

    [Theory]
    [MemberData(nameof(SourceListLayouts))]
    public async Task TypedSourceListSurvivesStructuralSpellingChanges(string player, string list, string source)
    {
        var descriptor = new Dictionary<string, object> { [source] = Target, ["mime_type"] = "video/mp4" };
        var config = new Dictionary<string, object>
        {
            ["props"] = new { pageProps = new Dictionary<string, object>
            {
                [player] = new Dictionary<string, object> { [list] = new[] { descriptor } },
                ["recommendations"] = new[] { new { sources = new[] { new { src = Decoy } } } }
            } }
        };
        await AssertExact(config);
    }

    public static IEnumerable<object[]> SingleSourceLayouts()
    {
        foreach (string player in new[] { "player", "media", "VideoConfig", "PLAYBACK", "video" })
        foreach (string source in new[] { "src", "file", "video_url", "playback-url", "url" })
        foreach (bool nested in new[] { false, true })
            yield return [player, source, nested];
    }

    [Theory]
    [MemberData(nameof(SingleSourceLayouts))]
    public async Task TypedSingularPlayerSourceSurvivesWrapperChanges(string player, string source, bool nested)
    {
        var descriptor = new Dictionary<string, object> { [source] = Target, ["content_type"] = "video/mp4" };
        var config = new Dictionary<string, object>
        {
            [player] = nested ? new Dictionary<string, object> { ["config"] = descriptor } : descriptor,
            ["ads"] = new { sources = new[] { Decoy } }
        };
        await AssertExact(config);
    }

    [Fact]
    public async Task RepeatedEquivalentPlayerConfigurationsAreNotAmbiguous()
    {
        var source = new { sources = new[] { new { src = Target, type = "video/mp4" } } };
        await AssertExact(new { player = source, video = source });
    }

    [Fact]
    public async Task TwoDistinctPlayerConfigurationsAreNotCombined()
    {
        await AssertRefused(new
        {
            player = new { src = Target, type = "video/mp4" },
            video = new { src = Decoy, type = "video/mp4" }
        });
    }

    [Fact]
    public async Task RootSourceListDoesNotHideAnotherExplicitPlayer()
    {
        await AssertRefused(new
        {
            sources = new[] { new { src = Target, type = "video/mp4" } },
            player = new { src = Decoy, type = "video/mp4" }
        });
    }

    [Fact]
    public async Task UnrelatedUrlFieldsAndRecommendationsAreNotPlayerEvidence()
    {
        await AssertRefused(new { url = Decoy, recommendations = new[] { new { player = new { src = Target } } } });
    }

    [Fact]
    public async Task ConflictingAliasKeysAreNotResolvedByPropertyOrder()
    {
        await AssertRefused(new { player = new Dictionary<string, object>
        {
            ["video_url"] = Target, ["video-url"] = Decoy, ["mimeType"] = "video/mp4"
        } });
    }

    [Fact]
    public async Task BudgetExhaustionCannotProveAUniquePlayer()
    {
        var config = new Dictionary<string, object> { ["player"] = new { src = Target, type = "video/mp4" } };
        for (int i = 0; i < 33_000; i++) config["irrelevant" + i] = i;
        await AssertRefused(config);
    }

    [Fact]
    public async Task ExplicitPlayerConfigAssignmentCanDeclareSingleSource()
    {
        string body = "<script>window.playerConfig = " + JsonSerializer.Serialize(new { file = Target, type = "video/mp4" }) + ";</script>";
        var h = Handler(body);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(Page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(Target, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://player-config.example/watch/9007199254740993")]
    [InlineData("https://player-config.example/watch?id=9007199254740993")]
    public async Task ExactNumericProgramIdentitySelectsOnlyItsOwnMedia(string page)
    {
        var config = new { items = new[]
        {
            new { id = 9007199254740992L, video_url = Decoy },
            new { id = 9007199254740993L, video_url = Target }
        }};
        var h = new FakeHttpHandler().Add(page, "<script type=\"application/json\">" +
            JsonSerializer.Serialize(config) + "</script>", "text/html")
            .AddMedia(Target, "video/mp4", 4096).AddMedia(Decoy, "video/mp4", 4096);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(Target, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
    }

    [Fact]
    public async Task UnusableMatchedProgramCannotSelectAnUnrelatedNeighbour()
    {
        string page = Page + "/9007199254740993";
        var config = new { items = new[]
        {
            new { id = 9007199254740992L, video_url = Decoy },
            new { id = 9007199254740993L, video_url = "blob:unavailable" }
        }};
        var h = new FakeHttpHandler().Add(page, "<script type=\"application/json\">" +
            JsonSerializer.Serialize(config) + "</script>", "text/html").AddMedia(Decoy, "video/mp4", 4096);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
    }

    [Theory]
    [InlineData("uri")]
    [InlineData("href")]
    [InlineData("location")]
    [InlineData("media_locator")]
    [InlineData("link")]
    [InlineData("source")]
    [InlineData("stream")]
    public async Task TypedRepresentationCanProposeAnAlternativeAddressField(string address)
    {
        var source = new Dictionary<string, object> { [address] = Target, ["mime_type"] = "video/mp4" };
        await AssertExact(new { player = new { sources = new[] { source } } });
    }

    [Fact]
    public async Task UntypedOrCompetingWeakAddressesAreNotProvenMedia()
    {
        await AssertRefused(new { player = new { sources = new[] { new { uri = Decoy } } } });
        await AssertRefused(new { player = new { sources = new[] { new { uri = Target, href = Decoy, type = "video/mp4" } } } });
    }

    [Fact]
    public async Task RepeatedKnownAddressDoesNotAdmitAWeakDecoy()
    {
        object[] sources = [new { src = Target, type = "video/mp4" }, new { src = Target, href = Decoy, type = "video/mp4" }];
        await AssertExact(new { player = new { sources } });
    }

    [Fact]
    public async Task QualityKeyedRepresentationMapAndSingleDescriptorAreDiscovered()
    {
        await AssertExact(new { player = new { sources = new Dictionary<string, object>
        {
            ["720p"] = new { uri = Target, mime_type = "video/mp4" }
        } } });
        await AssertExact(new { player = new { sources = new { href = Target, type = "video/mp4" } } });
        await AssertRefused(new { player = new { sources = new Dictionary<string, object>
        {
            ["720p"] = new { uri = Target, mime_type = "video/mp4" },
            ["another-program"] = new { uri = Decoy, mime_type = "video/mp4" }
        } } });
    }

    [Fact]
    public async Task ContextualManifestRoleCanDescribeAnExtensionlessResource()
    {
        const string manifest = "https://player-config.example/manifest-object";
        string html = "<script type=\"application/json\">" +
            JsonSerializer.Serialize(new { player = new { hls = manifest } }) + "</script>";
        var h = Handler(html).Add(manifest, "#EXTM3U\n#EXTINF:2,\nsegment.ts\n#EXT-X-ENDLIST\n", "application/vnd.apple.mpegurl");
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(Page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(StreamProtocol.Hls, Assert.Single(result.Item!.Representations).Protocol);
    }

    [Fact]
    public async Task StructuredRepresentationFactsSurvivePageScanning()
    {
        var h = Config(new { player = new { sources = new[] { new { uri = Target, type = "video/mp4", bitrate = 850000, height = 720 } } } });
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(Page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(850, Assert.Single(result.Item!.Representations).BitrateKbps);
    }

    [Fact]
    public async Task ExactProgramBeyondFirst64FeedItemsIsFoundWithoutProbingNeighbours()
    {
        const string id = "1234567890123456789";
        string page = "https://www.tiktok.com/@fixture/video/" + id;
        var items = Enumerable.Range(0, 80).Select(i => new { id = (9000000000000000000L + i).ToString(),
            shortcode_media = new { sources = new[] { new { uri = Decoy, type = "video/mp4" } } } })
            .Append(new { id, shortcode_media = new { sources = new[] { new { uri = Target, type = "video/mp4" } } } }).ToArray();
        string html = "<script type=\"application/json\">" + JsonSerializer.Serialize(new { items }) + "</script>";
        var h = new FakeHttpHandler().Add(page, html, "text/html").AddMedia(Target, "video/mp4", 4096).AddMedia(Decoy, "video/mp4", 4096);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(id, result.Item!.VerifiedPostId);
        Assert.Equal(Target, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
    }

    private static FakeHttpHandler Handler(string body) => new FakeHttpHandler()
        .Add(Page, body, "text/html").AddMedia(Target, "video/mp4", 4096).AddMedia(Decoy, "video/mp4", 4096);
    private static FakeHttpHandler Config(object config) => Handler("<script type=\"application/json\">" +
        JsonSerializer.Serialize(config) + "</script>");

    private static async Task AssertExact(object config)
    {
        var h = Config(config);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(Page), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(Target, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Decoy);
    }

    private static async Task AssertRefused(object config)
    {
        var h = Config(config);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(T.Req(Page), CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == Target || request.Url.AbsoluteUri == Decoy);
    }
}
