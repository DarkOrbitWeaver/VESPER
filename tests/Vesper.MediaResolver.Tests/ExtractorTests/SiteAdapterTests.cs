using System.Text.Json;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Extractors;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Playlists;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

/// <summary>
/// Offline regression tests against synthetic fixtures (see Fixtures/FIXTURES.md). They prove parsing and typed behaviour,
/// not that the live site still serves this shape.
/// </summary>
public class SiteAdapterTests(ITestOutputHelper output)
{
    private const string HlsMime = "application/vnd.apple.mpegurl";
    private const string DashMime = "application/dash+xml";

    private static FakeHttpHandler WithHls(FakeHttpHandler h, string host, string path = "master.m3u8") => h
        .AddFile($"https://{host}/{path}", "hls_master.m3u8", HlsMime)
        .AddFile($"https://{host}/v360/prog.m3u8", "hls_media_vod.m3u8", HlsMime);

    private static async Task<MediaDiscoveryResult> Resolve(FakeHttpHandler h, string url, CollectionIntent intent = CollectionIntent.Auto, string? token = null)
    {
        using var resolver = T.Resolver(h);
        return await resolver.ResolveAsync(T.Req(url, intent, token), CancellationToken.None);
    }

    // ---------------------------------------------------------------------------------------------- Instagram

    private const string InstagramPage = "https://www.instagram.com/reel/FixtureCode/";

    private static string InstagramEmbeddedPage(string first, string second)
    {
        var data = new
        {
            data = new
            {
                xig_polaris_media = new
                {
                    if_not_gated_logged_out = new
                    {
                        media_type = "VIDEO",
                        video_duration = 12.5,
                        video_versions = new[]
                        {
                            new { url = first, width = 720, height = 1280 },
                            new { url = second, width = 1080, height = 1920 }
                        }
                    }
                }
            }
        };
        return "<html><head><title>Fixture Reel</title><meta property=\"og:image\" content=\"https://scontent.cdninstagram.com/thumb.jpg\"></head>"
            + "<script data-sjs>" + JsonSerializer.Serialize(data) + "</script></html>";
    }

    private static string InstagramCarouselPage(string first, string second)
    {
        object[] slides =
        [
            new
            {
                id = "clip-one", media_type = "VIDEO", video_duration = 5,
                video_versions = new[] { new { url = first, width = 720, height = 1280 } }
            },
            new
            {
                id = "photo-only", media_type = "IMAGE", video_duration = 0,
                video_versions = Array.Empty<object>()
            },
            new
            {
                id = "clip-two", media_type = "VIDEO", video_duration = 8,
                video_versions = new[] { new { url = second, width = 1080, height = 1920 } }
            }
        ];
        var data = new
        {
            data = new
            {
                xig_polaris_media = new
                {
                    if_not_gated_logged_out = new
                    {
                        shortcode = "FixtureCode",
                        caption = new { text = "Two clips" },
                        owner = new { username = "fixture_creator" },
                        carousel_media = slides
                    }
                }
            }
        };
        return "<html><head><title>Two clips</title></head><script data-sjs>"
            + JsonSerializer.Serialize(data) + "</script></html>";
    }

    [Theory]
    [InlineData(InstagramPage)]
    [InlineData("https://www.instagram.com/fixture.user/reel/FixtureCode/")]
    public async Task Instagram_UsesEmbeddedWholeObjectChoicesThroughSharedValidation(string page)
    {
        const string first = "https://scontent.cdninstagram.com/video-720.mp4?token=short";
        const string second = "https://scontent.cdninstagram.com/video-1080.mp4?token=short";
        var h = new FakeHttpHandler()
            .Add(page, InstagramEmbeddedPage(first, second))
            .AddMedia(first, "video/mp4", 7200)
            .AddMedia(second, "video/mp4", 10800);

        MediaDiscoveryResult result = await Resolve(h, page);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("instagram", result.Item!.Provider);
        Assert.Equal("FixtureCode", result.Item.MediaId);
        Assert.Equal("Fixture Reel", result.Item.Title);
        Assert.Equal(TimeSpan.FromSeconds(12.5), result.Item.Duration);
        Assert.Equal([1280, 1920], result.Item.Representations.Select(format => format.Height).Order().ToArray());
        Assert.All(h.Requests.Where(request => request.Url.Host == "scontent.cdninstagram.com"), request =>
            Assert.Equal("https://www.instagram.com/", request.Headers["Referer"]));
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsolutePath.Contains("/api/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(404, false)]
    [InlineData(403, false)]
    public async Task Instagram_ExactGraphQlRecordCannotBeMixedWithPageWideVideo(int status, bool success)
    {
        const string chosen = "https://scontent.cdninstagram.com/exact.mp4";
        const string neighbor = "https://scontent.cdninstagram.com/neighbor.mp4";
        string body = """
            <script type="application/json">{"data":{"xdt_shortcode_media":{"shortcode":"FixtureCode","id":"123456789","video_url":"https://scontent.cdninstagram.com/exact.mp4","dimensions":{"width":720,"height":1280}}}}</script>
            <video src="https://scontent.cdninstagram.com/neighbor.mp4"></video>
            """;
        var handler = new FakeHttpHandler().Add(InstagramPage, body).Add(neighbor, "unrelated", "video/mp4");
        if (success) handler.AddMedia(chosen);
        else handler.Add(chosen, "unavailable", status: status);
        var result = await Resolve(handler, InstagramPage);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(0, handler.Count(neighbor));
        if (success)
        {
            Assert.Equal("FixtureCode", result.Item!.VerifiedPostId);
            Assert.Equal(chosen, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        }
    }

    [Fact]
    public async Task Instagram_PrefersTheRequestedReelOverOtherEmbeddedVideos()
    {
        const string unrelated = "https://scontent.cdninstagram.com/other-reel.mp4";
        const string unlabelled = "https://scontent.cdninstagram.com/unlabelled.mp4";
        const string requested = "https://scontent.cdninstagram.com/requested-reel.mp4";
        string page = $$$"""
            <script data-sjs>{"if_not_gated_logged_out":{"code":"OtherReel","video_url":"{{{unrelated}}}"}}</script>
            <script data-sjs>{"if_not_gated_logged_out":{"video_url":"{{{unlabelled}}}"}}</script>
            <script data-sjs>{"if_not_gated_logged_out":{"shortcode":"FixtureCode","id":"123456789","video_url":"{{{requested}}}"}}</script>
            """;
        var h = new FakeHttpHandler().Add(InstagramPage, page)
            .AddMedia(unrelated, "video/mp4", 1000)
            .AddMedia(unlabelled, "video/mp4", 1000)
            .AddMedia(requested, "video/mp4", 1000);

        MediaDiscoveryResult result = await Resolve(h, InstagramPage);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(requested, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal("123456789", result.Item.MediaId);
        Assert.Equal("FixtureCode", result.Item.VerifiedPostId);
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsoluteUri == unrelated || request.Url.AbsoluteUri == unlabelled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Instagram_RefusesCompetingMediaWithoutARequestedShortcode(bool labelled, bool duplicate)
    {
        const string first = "https://scontent.cdninstagram.com/unlabelled-one.mp4";
        const string second = "https://scontent.cdninstagram.com/unlabelled-two.mp4";
        string Script(string url, string? code) => "<script data-sjs>"
            + JsonSerializer.Serialize(new { if_not_gated_logged_out = new { code, video_url = url } })
            + "</script>";
        string page = Script(first, null) + Script(duplicate ? first : second, labelled ? "OtherReel" : null);
        var h = new FakeHttpHandler().Add(InstagramPage, page)
            .AddMedia(first, "video/mp4", 1000)
            .AddMedia(second, "video/mp4", 1000);

        MediaDiscoveryResult result = await Resolve(h, InstagramPage);

        if (duplicate)
        {
            Assert.True(result.IsSuccess, result.Error?.Diagnostic);
            Assert.Equal(first, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        }
        else
        {
            Assert.Equal(MediaErrorCode.BrowserContextRequired, result.Error!.Code);
            Assert.Single(h.Requests);
        }
    }

    [Fact]
    public async Task Instagram_LoginRedirectIsExplainedWithoutTryingPrivateEndpoints()
    {
        const string login = "https://www.instagram.com/accounts/login/?next=%2Freel%2FFixtureCode%2F";
        var h = new FakeHttpHandler()
            .AddRedirect(InstagramPage, login)
            .Add(login, "<html>Sign in</html>");

        MediaDiscoveryResult result = await Resolve(h, InstagramPage);

        Assert.Equal(MediaErrorCode.LoginRequired, result.Error!.Code);
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task Instagram_DoesNotTreatLookalikeHostAsItsLoginPage()
    {
        const string lookalike = "https://evilinstagram.com/accounts/login/";
        var h = new FakeHttpHandler()
            .AddRedirect(InstagramPage, lookalike)
            .Add(lookalike, "<html>{\"login_required\":true}</html>");

        MediaDiscoveryResult result = await Resolve(h, InstagramPage);

        Assert.Equal(MediaErrorCode.BrowserContextRequired, result.Error!.Code);
    }

    [Fact]
    public async Task Instagram_PageTitleAloneDoesNotBecomeAPlayableMediaResult()
    {
        var h = new FakeHttpHandler().Add(InstagramPage, "<html><title>Title only</title></html>");

        MediaDiscoveryResult result = await Resolve(h, InstagramPage);

        Assert.False(result.IsSuccess);
        Assert.Equal(MediaErrorCode.BrowserContextRequired, result.Error!.Code);
        Assert.Contains("no verified playable URL", result.Error.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Requests);
    }

    [Fact]
    public async Task Instagram_ReelsFeedLayoutSkipsConfigScriptsAndExtractsExactShortcodeRecord()
    {
        const string reelsPage = "https://www.instagram.com/reels/DgYHJYnixZa/";
        const string exactVideo = "https://scontent.cdninstagram.com/v/exact-reel.mp4";
        const string neighborVideo = "https://scontent.cdninstagram.com/v/neighbor-reel.mp4";
        string filler = string.Concat(Enumerable.Range(0, 24)
            .Select(i => $"<script type=\"application/json\" data-sjs>{{\"qpl\":{i},\"theme\":\"dark\"}}</script>"));
        string relayStore = """
            <script type="application/json" data-sjs>
            {"require":[["ScheduledServerJS","handle",null,[{"__bbox":{"result":{"data":{"xdt_api__v1__clips__home__connection_v2":{"edges":[
              {"node":{"media":{"code":"NeighborBefore","pk":"111","video_versions":[{"url":"https://scontent.cdninstagram.com/v/neighbor-reel.mp4","width":720,"height":1280}]}}},
              {"node":{"media":{"code":"DgYHJYnixZa","pk":"987654321","video_duration":14.5,"caption":{"text":"Exact reel"},"user":{"username":"creator"},"video_versions":[{"url":"https://scontent.cdninstagram.com/v/exact-reel.mp4","width":1080,"height":1920}]}}}
            ]}}}}}] ]]}
            </script>
            """;
        var h = new FakeHttpHandler()
            .Add(reelsPage, "<html>" + filler + relayStore + "</html>")
            .AddMedia(exactVideo, "video/mp4", 240_000)
            .AddMedia(neighborVideo, "video/mp4", 240_000);

        MediaDiscoveryResult result = await Resolve(h, reelsPage);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("DgYHJYnixZa", result.Item!.VerifiedPostId);
        Assert.Equal("987654321", result.Item.MediaId);
        Assert.Equal(exactVideo, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        Assert.Equal(0, h.Count(neighborVideo));
    }

    [Fact]
    public async Task Instagram_PluralReelsCanonicalLinkUsesSingularReelPublicEmbedAndClassifiesHttpErrorPage()
    {
        const string reelsPage = "https://www.instagram.com/reels/DgYHJYnixZa/";
        const string embed = "https://www.instagram.com/reel/DgYHJYnixZa/embed/";
        const string video = "https://scontent.cdninstagram.com/v/embed-reel.mp4";
        string inner = JsonSerializer.Serialize(new
        {
            context = new { shortcode = "DgYHJYnixZa", copyright_blocked = false },
            gql_data = new { shortcode_media = new { shortcode = "DgYHJYnixZa", is_video = true, is_private = false, video_url = video } }
        });
        string embedBody = "<script>s.handle(" + JsonSerializer.Serialize(new { records = new[] { new { contextJSON = inner } } }) + ");</script>";
        var h = new FakeHttpHandler()
            .Add(reelsPage, $"<html><link rel=\"canonical\" href=\"{reelsPage}\"></html>")
            .Add(embed, embedBody)
            .AddMedia(video, "video/mp4", 180_000);

        MediaDiscoveryResult resolved = await Resolve(h, reelsPage);
        Assert.True(resolved.IsSuccess, resolved.Error?.Diagnostic);
        Assert.Equal("DgYHJYnixZa", resolved.Item!.VerifiedPostId);
        Assert.Equal(video, Assert.Single(resolved.Item.Representations).Url.AbsoluteUri);

        // Soft-404 PolarisErrorRoot shell on HTTP 200 is classified as VideoUnavailable, not BrowserContextRequired.
        var unavailableHandler = new FakeHttpHandler().Add(reelsPage,
            "<html><script type=\"application/json\" data-sjs>{\"entryPoint\":{\"__dr\":\"PolarisErrorRoot.entrypoint\"},\"polarisRouteConfig\":{\"pageID\":\"httpErrorPage\"}}</script></html>");
        MediaDiscoveryResult unavailable = await Resolve(unavailableHandler, reelsPage);
        Assert.False(unavailable.IsSuccess);
        Assert.Equal(MediaErrorCode.VideoUnavailable, unavailable.Error!.Code);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("neighbor", false)]
    [InlineData("copyright", false)]
    [InlineData("private", false)]
    [InlineData("spoof-host", false)]
    [InlineData("ambiguous", false)]
    [InlineData("redirect", false)]
    [InlineData("rate-limit", false)]
    [InlineData("original-refusal", false)]
    public async Task Instagram_PublicEmbedRequiresExactUnrestrictedPost(string mode, bool success)
    {
        const string embed = "https://www.instagram.com/reel/FixtureCode/embed/";
        const string video = "https://scontent.cdninstagram.com/video.mp4";
        string code = mode == "neighbor" ? "AnotherCode" : "FixtureCode";
        string Inner(string url) => JsonSerializer.Serialize(new
        {
            context = new { shortcode = code, copyright_blocked = mode == "copyright" },
            gql_data = new { shortcode_media = new { shortcode = code, is_video = true,
                is_private = mode == "private", video_url = url } }
        });
        string body = "<script>s.handle(" + JsonSerializer.Serialize(new
        {
            records = mode == "ambiguous"
                ? new[] { new { contextJSON = Inner(video) }, new { contextJSON = Inner(video + "?different=1") } }
                : new[] { new { contextJSON = Inner(mode == "spoof-host" ? "https://cdninstagram.com.invalid/video.mp4" : video) } }
        }) + ");</script>";
        var h = new FakeHttpHandler()
            .Add(InstagramPage, "<html><title>Fixture</title><link rel=\"canonical\" href=\"" + InstagramPage + "\">"
                + (mode == "original-refusal" ? "<script>{\"challenge_required\": true}</script>" : "") + "</html>")
            .AddMedia(video, "video/mp4", 12000);
        if (mode == "redirect") h.AddRedirect(embed, "https://www.instagram.com/accounts/login/")
            .Add("https://www.instagram.com/accounts/login/", body);
        else if (mode == "rate-limit") h.Add(embed, "", status: 429);
        else h.Add(embed, body);
        var result = await Resolve(h, InstagramPage);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success ? 1 : 0, h.Requests.Count(r => r.Url.AbsoluteUri == video));
        Assert.Equal(mode == "original-refusal" ? 0 : 1, h.Requests.Count(r => r.Url.AbsoluteUri == embed));
        if (success) Assert.Equal("FixtureCode", result.Item!.VerifiedPostId);
        if (mode == "rate-limit") Assert.Equal(MediaErrorCode.RateLimited, result.Error!.Code);
        if (mode is "copyright" or "private") Assert.Equal(MediaErrorCode.AuthorizationRequired, result.Error!.Code);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("slug", true)]
    [InlineData("canonical-slug", true)]
    [InlineData("slug-wrong-canonical", false)]
    [InlineData("slug-refusal", false)]
    [InlineData("dead-page-video", true)]
    [InlineData("refused-page-video", false)]
    [InlineData("neighbor", false)]
    [InlineData("mixed", false)]
    [InlineData("live", false)]
    public async Task Facebook_PublicEmbedRequiresExactSingleFiniteVideo(string mode, bool success)
    {
        const string id = "123456789012345";
        string title = mode.StartsWith("slug", StringComparison.Ordinal) ? "a-public-video/" : "";
        string page = "https://www.facebook.com/fixture/videos/" + title + id + "/";
        string canonical = mode == "canonical-slug" ? "https://www.facebook.com/fixture/videos/a-public-video/" + id + "/"
            : "https://www.facebook.com/reel/" + (mode == "slug-wrong-canonical" ? "123456789012346" : id) + "/";
        string embed = "https://www.facebook.com/plugins/video.php?href=" + Uri.EscapeDataString(page);
        const string video = "https://video.fbcdn.net/video.mp4";
        const string pageVideo = "https://video.fbcdn.net/page-video.mp4";
        var record = new { video_id = mode == "neighbor" ? "123456789012346" : id,
            is_live_stream = mode == "live", is_hls = false, sd_src = video };
        string body = "<script>s.handle(" + JsonSerializer.Serialize(new
        {
            video_id = id, videoData = mode == "mixed" ? new[] { record, record } : new[] { record }
        }) + ");</script>";
        string refusal = mode == "slug-refusal" ? "<script>{\"login_required\":true}</script>" : "";
        string pageSource = mode is "dead-page-video" or "refused-page-video"
            ? "<video src=\"" + pageVideo + "\"></video>" : "";
        var h = new FakeHttpHandler()
            .Add(page, "<html><title>Fixture</title><link rel=\"canonical\" href=\"" + canonical + "\">" + refusal + pageSource + "</html>")
            .Add(embed, body).AddMedia(video, "video/mp4", 12000);
        if (pageSource.Length > 0)
            h.Add(pageVideo, "", status: mode == "dead-page-video" ? 404 : 403);
        var result = await Resolve(h, page);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(mode is "slug-wrong-canonical" or "slug-refusal" or "refused-page-video" ? 0 : 1, h.Count(embed));
        Assert.Equal(success ? 1 : 0, h.Requests.Count(r => r.Url.AbsoluteUri == video));
        if (success) Assert.Equal(id, result.Item!.VerifiedPostId);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("neighbor", false)]
    [InlineData("drm", false)]
    [InlineData("spoof", false)]
    [InlineData("rate", false)]
    public async Task Facebook_DirectPluginUrlUsesItsExactEmbeddedVideo(string mode, bool success)
    {
        const string id = "123456789012345";
        const string video = "https://video.fbcdn.net/exact.mp4";
        const string neighbor = "https://video.fbcdn.net/neighbor.mp4";
        string post = mode == "spoof" ? "https://facebook.com.invalid/reel/" + id : "https://www.facebook.com/watch/?v=" + id;
        string page = "https://www.facebook.com/plugins/video.php?href=" + Uri.EscapeDataString(post);
        var record = new { video_id = mode == "neighbor" ? "123456789012346" : id,
            is_live_stream = false, is_hls = false, is_drm = mode == "drm", sd_src = video };
        string body = "<script type=\"application/json\">" + JsonSerializer.Serialize(new { video_id = id, videoData = new[] { record } })
            + "</script><video src=\"" + neighbor + "\"></video>";
        var handler = new FakeHttpHandler().Add(page, body, status: mode == "rate" ? 429 : 200)
            .AddMedia(video).AddMedia(neighbor);
        var result = await Resolve(handler, page);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(0, handler.Count(neighbor));
        Assert.Equal(success ? 1 : 0, handler.Count(video));
        if (success) Assert.Equal(id, result.Item!.VerifiedPostId);
    }

    [Fact]
    public async Task Instagram_CarouselListsOnlyVerifiedVideoSlidesAsSeparateItems()
    {
        const string first = "https://scontent.cdninstagram.com/clip-one.mp4?token=short";
        const string second = "https://scontent.cdninstagram.com/clip-two.mp4?token=short";
        var h = new FakeHttpHandler()
            .Add(InstagramPage, InstagramCarouselPage(first, second))
            .AddMedia(first, "video/mp4", 7200)
            .AddMedia(second, "video/mp4", 10800);

        MediaDiscoveryResult result = await Resolve(h, InstagramPage, CollectionIntent.CollectionOnly);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        MediaCollection collection = result.Collection!;
        Assert.Equal(CollectionKind.Album, collection.Kind);
        Assert.Equal(["clip-one", "clip-two"], collection.Entries.Select(entry => entry.MediaId).ToArray());
        Assert.All(collection.Entries, entry => Assert.NotEmpty(entry.Resolved!.Representations));
        Assert.DoesNotContain(h.Requests, request => request.Url.AbsolutePath.Contains("/api/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Instagram_ItemDiscoveryDoesNotPrefetchTheWholeCarousel()
    {
        const string first = "https://scontent.cdninstagram.com/clip-one.mp4?token=short";
        const string second = "https://scontent.cdninstagram.com/clip-two.mp4?token=short";
        var h = new FakeHttpHandler()
            .Add(InstagramPage, InstagramCarouselPage(first, second))
            .AddMedia(first, "video/mp4", 7200)
            .AddMedia(second, "video/mp4", 10800);

        MediaDiscoveryResult result = await Resolve(h, InstagramPage, CollectionIntent.ItemOnly);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("clip-one", result.Item!.MediaId);
        Assert.Equal(CollectionKind.Album, result.Item.Related!.Kind);
        // Only the requested clip is touched: one probe and one bounded read of its start.
        Assert.Single(h.Requests.Where(request => request.Url.Host == "scontent.cdninstagram.com")
            .Select(request => request.Url.AbsoluteUri).Distinct());
    }

    [Theory]
    [InlineData("1", false, "clip-one")]
    [InlineData("2", false, null)]
    [InlineData("3", false, "clip-two")]
    [InlineData("3", true, null)]
    [InlineData("4", false, null)]
    [InlineData("0", false, null)]
    [InlineData("01", false, null)]
    [InlineData("abc", false, null)]
    [InlineData("1,3", false, null)]
    public async Task Instagram_ExplicitSlideNeverSubstitutesAnotherVideo(string index, bool unavailable, string? expected)
    {
        const string first = "https://scontent.cdninstagram.com/clip-one.mp4?token=short";
        const string second = "https://scontent.cdninstagram.com/clip-two.mp4?token=short";
        string page = InstagramPage + "?img_index=" + Uri.EscapeDataString(index);
        var h = new FakeHttpHandler()
            .Add(page, InstagramCarouselPage(first, second) + "<video src=\"" + first + "\"></video>")
            .AddMedia(first, "video/mp4", 7200);
        if (unavailable) h.Add(second, "", status: 404);
        else h.AddMedia(second, "video/mp4", 7200);
        var result = await Resolve(h, page, CollectionIntent.ItemOnly);
        Assert.Equal(expected is not null, result.IsSuccess);
        if (expected is not null) Assert.Equal(expected, result.Item!.MediaId);
        if (index != "1") Assert.Equal(0, h.Count(first));
        if (index != "3") Assert.Equal(0, h.Count(second));
    }

    [Fact]
    public async Task Instagram_ExplicitCollectionStillReviewsAllSlides()
    {
        const string first = "https://scontent.cdninstagram.com/clip-one.mp4?token=short";
        const string second = "https://scontent.cdninstagram.com/clip-two.mp4?token=short";
        string page = InstagramPage + "?img_index=3";
        var h = new FakeHttpHandler().Add(page, InstagramCarouselPage(first, second))
            .AddMedia(first).AddMedia(second);
        var result = await Resolve(h, page, CollectionIntent.CollectionOnly);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(["clip-one", "clip-two"], result.Collection!.Entries.Select(x => x.MediaId).ToArray());
    }

    // ---------------------------------------------------------------------------------------------- Vimeo

    [Fact]
    public async Task Vimeo_ReturnsProgressiveHlsSubtitlesAndExpiry()
    {
        var h = WithHls(new FakeHttpHandler(), "adaptive.vimeo-fixture.example")
            .AddFile("https://player.vimeo.com/video/76979871/config", "vimeo_config.json");
        var res = await Resolve(h, "https://vimeo.com/76979871");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("vimeo", item.Provider);
        Assert.Equal("76979871", item.MediaId);
        Assert.Equal("Fixture Vimeo Video", item.Title);
        Assert.Equal(TimeSpan.FromSeconds(62), item.Duration);
        Assert.Equal("Fixture Owner", item.Uploader);
        Assert.Contains(item.Representations, r => r.Protocol == StreamProtocol.Http && r.Height == 720 && r.Container == "mp4");
        Assert.Contains(item.Representations, r => r.Protocol == StreamProtocol.Hls);
        Assert.Contains(item.Subtitles, s => s.Url.AbsoluteUri == "https://player.vimeo.com/texttrack/1.vtt");
        Assert.Contains(item.Subtitles, s => s.Format == "hls-webvtt" && s.Language == "en");
        Assert.Equal("https://i.vimeocdn.com/video/1-1280.jpg", item.Thumbnail!.AbsoluteUri);
        Assert.NotNull(item.EarliestExpiry);
        Assert.All(item.Representations, r => Assert.Equal("https://vimeo.com/", r.Context.Referer));
    }

    [Fact]
    public async Task Vimeo_UnlistedHash_IsForwardedToTheConfigRequest()
    {
        var h = WithHls(new FakeHttpHandler(), "adaptive.vimeo-fixture.example")
            .AddFile("https://player.vimeo.com/video/76979871/config?h=abcdef1234", "vimeo_config.json");
        var res = await Resolve(h, "https://vimeo.com/76979871/abcdef1234");
        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        Assert.Single(h.Requests, r => r.Url.AbsoluteUri.Contains("config?h=abcdef1234", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Vimeo_PrivateVideo_ReportsLoginRequired_AndMissingVideoReportsUnavailable()
    {
        var priv = new FakeHttpHandler().Add("https://player.vimeo.com/video/111111/config", "{}", "application/json", 403);
        var r1 = await Resolve(priv, "https://vimeo.com/111111");
        Assert.Equal(MediaErrorCode.LoginRequired, r1.Error!.Code);
        Assert.True(r1.Error.BrowserMayHelp);

        var gone = new FakeHttpHandler().Add("https://player.vimeo.com/video/222222/config", "{\"message\":\"Video not found\"}", "application/json");
        var r2 = await Resolve(gone, "https://vimeo.com/222222");
        Assert.Equal(MediaErrorCode.VideoUnavailable, r2.Error!.Code);
    }

    [Fact]
    public async Task Vimeo_UsesOnlyScopedBrowserCredentialsAndRejectsWrongConfigIdentity()
    {
        const string page = "https://player.vimeo.com/video/76979871";
        const string config = page + "/config";
        const string cdn = "https://vod.vimeo-fixture.example/720.mp4";
        var handler = WithHls(new FakeHttpHandler(), "adaptive.vimeo-fixture.example")
            .AddFile(config, "vimeo_config.json");
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page),
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Authorization = new BrowserAuthorization
                {
                    Origin = "https://player.vimeo.com", ConsentGranted = true, CookieHeader = "session=fixture",
                    HostCookies = new() { [cdn] = "media=fixture" }
                }
            }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("session=fixture", Assert.Single(handler.Requests, req => req.Url.AbsoluteUri == config).Headers["Cookie"]);
        Assert.All(handler.Requests.Where(req => req.Url.Host == "adaptive.vimeo-fixture.example"), req => Assert.False(req.Headers.ContainsKey("Cookie")));
        var track = Assert.Single(result.Item!.Representations, r => r.Protocol == StreamProtocol.Http && r.Height == 720);
        Assert.Equal("media=fixture", track.Context.CookieFor(track.Url));
        Assert.Null(track.Context.CookieFor(new Uri("https://vod.vimeo-fixture.example/other.mp4")));

        var wrong = new FakeHttpHandler().Add(config, Fixture.Load("vimeo_config.json").Replace("76979871", "76979872"), "application/json");
        var mismatch = await Resolve(wrong, page);
        Assert.Equal(MediaErrorCode.SourceChanged, mismatch.Error!.Code);
        Assert.Single(wrong.Requests);
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    public async Task Vimeo_RecoversDeclaredDashAfterStructuralHlsFailureOnly(int status, bool success)
    {
        const string page = "https://vimeo.com/76979871";
        const string config = "https://player.vimeo.com/video/76979871/config";
        const string hls = "https://adaptive.vimeo-fixture.example/old.m3u8";
        const string dash = "https://adaptive.vimeo-fixture.example/new.mpd";
        var handler = new FakeHttpHandler().Add(config, """
            {"video":{"id":76979871,"duration":30},"request":{"files":{
              "hls":{"default_cdn":"primary","cdns":{"primary":{"url":"https://adaptive.vimeo-fixture.example/old.m3u8"}}},
              "dash":{"default_cdn":"primary","cdns":{"primary":{"url":"https://adaptive.vimeo-fixture.example/new.mpd"}}}
            }}}
            """, "application/json")
            .Add(hls, "not available", status: status)
            .AddFile(dash, "reddit_dash.mpd", "application/dash+xml");
        var result = await Resolve(handler, page);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(success ? 1 : 0, handler.Count(dash));
        if (success)
        {
            Assert.Contains(result.Item!.Representations, r => r.Id.StartsWith("vimeo-dash-", StringComparison.Ordinal) && r.HasVideo);
            Assert.Contains(result.Item.Representations, r => r.Id.StartsWith("vimeo-dash-", StringComparison.Ordinal) && !r.HasVideo && r.HasAudio);
        }
    }

    [Fact]
    public async Task Vimeo_UsesDeclaredSecondaryCdnWhenPrimaryManifestIsMissing()
    {
        const string page = "https://vimeo.com/76979871";
        const string config = "https://player.vimeo.com/video/76979871/config";
        const string missing = "https://adaptive.vimeo-fixture.example/missing.m3u8";
        const string current = "https://adaptive.vimeo-fixture.example/master.m3u8";
        var handler = WithHls(new FakeHttpHandler(), "adaptive.vimeo-fixture.example").Add(config, """
            {"video":{"id":76979871,"duration":62},"request":{"files":{
              "hls":{"default_cdn":"primary","cdns":{
                "secondary":{"url":"https://adaptive.vimeo-fixture.example/master.m3u8"},
                "primary":{"url":"https://adaptive.vimeo-fixture.example/missing.m3u8"}}}
            }}}
            """, "application/json").Add(missing, "gone", status: 404);
        var result = await Resolve(handler, page);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(1, handler.Count(missing));
        Assert.Equal(1, handler.Count(current));
        Assert.Contains(result.Item!.Representations, r => r.Protocol == StreamProtocol.Hls);
    }

    // ---------------------------------------------------------------------------------------------- Dailymotion

    [Fact]
    public async Task Dailymotion_ReturnsHlsAndMp4()
    {
        var h = WithHls(new FakeHttpHandler(), "cdn.dmcdn-fixture.example")
            .AddFile("https://www.dailymotion.com/player/metadata/video/x8abc12", "dailymotion_metadata.json");
        var res = await Resolve(h, "https://www.dailymotion.com/video/x8abc12");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("x8abc12", item.MediaId);
        Assert.Equal(TimeSpan.FromSeconds(95), item.Duration);
        Assert.Contains(item.Representations, r => r.Protocol == StreamProtocol.Http && r.Height == 480);
        Assert.Contains(item.Representations, r => r.Protocol == StreamProtocol.Hls);
        Assert.Equal("https://s1.dmcdn-fixture.example/720.jpg", item.Thumbnail!.AbsoluteUri);
        Assert.Contains(item.Subtitles, s => s.Url.AbsoluteUri == "https://static.dmcdn-fixture.example/en.vtt");
        Assert.Contains(item.Subtitles, s => s.Format == "hls-webvtt" && s.Language == "en");
    }

    [Fact]
    public async Task Dailymotion_ShortLinkWorks_AndGeoBlockIsTyped()
    {
        var h = new FakeHttpHandler().Add("https://www.dailymotion.com/player/metadata/video/x8abc12",
            "{\"error\":{\"title\":\"Content not available in your country\",\"message\":\"geoblocked\",\"code\":\"DM006\"}}", "application/json");
        var res = await Resolve(h, "https://dai.ly/x8abc12");
        Assert.Equal(MediaErrorCode.RegionRestricted, res.Error!.Code);
        Assert.True(res.Error.IsPermanent);
    }

    // ---------------------------------------------------------------------------------------------- Reddit

    private static FakeHttpHandler RedditServer() => new FakeHttpHandler()
        .AddFile("https://www.reddit.com/comments/abc123.json?raw_json=1&limit=1", "reddit_post.json")
        .AddFile("https://v.redd.it/abc123xyz/DASHPlaylist.mpd?a=1", "reddit_dash.mpd", DashMime);

    [Fact]
    public async Task Reddit_VideoAndAudioAreSeparate_SoSelectionRequiresMuxing()
    {
        var res = await Resolve(RedditServer(), "https://www.reddit.com/r/test/comments/abc123/fixture_title/");
        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;

        Assert.Equal("Fixture Reddit video", item.Title);
        Assert.Equal("u_fixture", item.Uploader);
        Assert.Equal(TimeSpan.FromSeconds(30), item.Duration);
        Assert.Equal(2, item.Representations.Count(r => r.Content == StreamContent.VideoOnly));
        Assert.Single(item.Representations, r => r.Content == StreamContent.AudioOnly);
        Assert.All(item.Representations, r => Assert.Equal(StreamProtocol.Http, r.Protocol));

        var sel = FormatSelector.Select(item, FormatPreferences.BestQuality).Selection!;
        Assert.Equal(1280, sel.Video!.Height);
        Assert.NotNull(sel.Audio);
        Assert.True(sel.NeedsMuxing);
    }

    [Fact]
    public async Task Reddit_ShortLinkResolvesTheSamePost()
    {
        var res = await Resolve(RedditServer(), "https://redd.it/abc123");
        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
    }

    [Fact]
    public async Task Reddit_PostWithoutHostedVideo_IsNotReportedAsDownloadable()
    {
        var h = new FakeHttpHandler().Add("https://www.reddit.com/comments/zzz999.json?raw_json=1&limit=1",
            "[{\"data\":{\"children\":[{\"data\":{\"id\":\"zzz999\",\"title\":\"text post\"}}]}}]", "application/json");
        var res = await Resolve(h, "https://www.reddit.com/r/test/comments/zzz999/text_post/");
        Assert.Equal(MediaErrorCode.NoDownloadableMedia, res.Error!.Code);
        Assert.False(res.Error.BrowserMayHelp);
        Assert.Single(h.Requests);
    }

    // ---------------------------------------------------------------------------------------------- Internet Archive

    [Fact]
    public async Task InternetArchive_Video_ListsFilesWithSizesAndSubtitles()
    {
        var h = new FakeHttpHandler().AddFile("https://archive.org/metadata/fixture_movie", "archive_video.json");
        var res = await Resolve(h, "https://archive.org/details/fixture_movie");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("Fixture Movie", item.Title);
        Assert.Equal(TimeSpan.FromSeconds(600.5), item.Duration);
        Assert.Equal(2, item.Representations.Count);
        var mp4 = item.Representations.Single(r => r.Container == "mp4");
        Assert.Equal("https://archive.org/download/fixture_movie/fixture_movie.mp4", mp4.Url.AbsoluteUri);
        Assert.Equal(52428800, mp4.FileSize);
        Assert.False(mp4.FileSizeIsEstimate);
        Assert.Equal(480, mp4.Height);
        Assert.Equal("en", Assert.Single(item.Subtitles).Language);
    }

    [Fact]
    public async Task InternetArchive_MultiTrackAudio_IsACollectionWithPreResolvedTracks()
    {
        var h = new FakeHttpHandler().AddFile("https://archive.org/metadata/fixture_album", "archive_album.json");
        var res = await Resolve(h, "https://archive.org/details/fixture_album");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var c = res.Collection!;
        Assert.Equal(3, c.Entries.Count);
        Assert.Equal(CollectionKind.Album, c.Kind);
        Assert.Equal(2, c.Entries[0].Resolved!.Representations.Count);          // mp3 + ogg of the same track
        Assert.Equal("https://archive.org/download/fixture_album/01%20-%20First.mp3",
            c.Entries[0].Resolved!.Representations.First(r => r.Container == "mp3").Url.AbsoluteUri);
        Assert.Equal(TimeSpan.FromSeconds(200), c.Entries[1].Duration);
        Assert.All(c.Entries, e => Assert.Equal(MediaKind.Audio, e.Resolved!.Kind));
    }

    [Fact]
    public async Task InternetArchive_ExplicitFileDoesNotSelectAnotherMovie()
    {
        var h = new FakeHttpHandler().Add("https://archive.org/metadata/movies", """
            {"metadata":{"title":"Two movies","mediatype":"movies"},"files":[
              {"name":"first.mp4","source":"original","height":720},
              {"name":"second.mp4","source":"original","height":720},
              {"name":"second.webm","source":"derivative","original":"second.mp4","height":720}]}
            """, "application/json");
        var second = await Resolve(h, "https://archive.org/details/movies/second.mp4");
        Assert.True(second.IsSuccess, second.Error?.Diagnostic);
        Assert.Equal(2, second.Item!.Representations.Count);
        Assert.All(second.Item.Representations, representation => Assert.Contains("/second.", representation.Url.AbsoluteUri));
        var collection = await Resolve(h, "https://archive.org/details/movies");
        Assert.Equal(2, collection.Collection!.Entries.Count);
        Assert.NotEqual(collection.Collection.Entries[0].MediaId, collection.Collection.Entries[1].MediaId);
        var missing = await Resolve(h, "https://archive.org/details/movies/missing.mp4");
        Assert.False(missing.IsSuccess);
    }

    [Fact]
    public async Task InternetArchive_MissingItem_IsUnavailable()
    {
        var h = new FakeHttpHandler().Add("https://archive.org/metadata/nothing_here", "{}", "application/json");
        var res = await Resolve(h, "https://archive.org/details/nothing_here");
        Assert.Equal(MediaErrorCode.VideoUnavailable, res.Error!.Code);
    }

    // ---------------------------------------------------------------------------------------------- PeerTube

    private const string PtId = "kkGMgK9ZtnKfYAgnEtQxbv";

    [Fact]
    public async Task PeerTube_ListsWebFilesAudioOnlyAndCaptions()
    {
        var h = new FakeHttpHandler()
            .AddFile($"https://peertube.example.org/api/v1/videos/{PtId}", "peertube_video.json")
            .Add($"https://peertube.example.org/api/v1/videos/{PtId}/captions",
                "{\"total\":1,\"data\":[{\"language\":{\"id\":\"en\",\"label\":\"English\"},\"captionPath\":\"/lazy-static/video-captions/x-en.vtt\"}]}", "application/json");
        var res = await Resolve(h, $"https://peertube.example.org/w/{PtId}");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("peertube", item.Provider);
        Assert.Equal(PtId, item.MediaId);
        Assert.Equal(3, item.Representations.Count);
        Assert.Contains(item.Representations, r => r.Content == StreamContent.AudioOnly);
        Assert.Equal("https://peertube.example.org/static/webseed/720.mp4", item.Representations.Single(r => r.Height == 720).Url.AbsoluteUri);
        Assert.Equal("https://peertube.example.org/lazy-static/video-captions/x-en.vtt", Assert.Single(item.Subtitles).Url.AbsoluteUri);
        Assert.Equal("https://peertube.example.org/lazy-static/thumbnails/x.jpg", item.Thumbnail!.AbsoluteUri);
    }

    [Fact]
    public async Task PeerTube_PathOnAnUnrelatedHost_FallsThroughInsteadOfClaimingSupport()
    {
        var h = new FakeHttpHandler();                           // everything 404s as plain text
        var res = await Resolve(h, "https://other.example.com/w/abcdef123456");
        Assert.False(res.IsSuccess);
        Assert.NotEqual("peertube", res.Item?.Provider);
        Assert.Single(h.Requests, r => r.Url.AbsoluteUri.Contains("/api/v1/videos/", StringComparison.Ordinal));            // probed once, then deferred to the generic adapter
    }

    [Fact]
    public async Task PeerTube_Playlist_PaginatesWithAToken()
    {
        string Videos(int total) => "{\"total\":" + total + ",\"data\":[" +
            "{\"video\":{\"shortUUID\":\"aaaaaaaaaaaaaaaaaaaaaa\",\"name\":\"V1\",\"duration\":10}}," +
            "{\"video\":{\"shortUUID\":\"bbbbbbbbbbbbbbbbbbbbbb\",\"name\":\"V2\",\"duration\":20}}]}";

        var h = new FakeHttpHandler()
            .Add("https://peertube.example.org/api/v1/video-playlists/pl1abcdefghij", "{\"displayName\":\"My list\",\"videosLength\":120}", "application/json")
            .Add("https://peertube.example.org/api/v1/video-playlists/pl1abcdefghij/videos?start=0&count=50", Videos(120), "application/json");
        var res = await Resolve(h, "https://peertube.example.org/w/p/pl1abcdefghij");

        Assert.True(res.IsSuccess || res.Status == DiscoveryStatus.Partial);
        var c = res.Collection!;
        Assert.Equal("My list", c.Title);
        Assert.Equal(2, c.Entries.Count);
        Assert.Equal("50", c.NextPageToken);
        Assert.False(c.IsComplete);
        Assert.Equal(120, c.TotalCount);
        Assert.Equal("https://peertube.example.org/w/aaaaaaaaaaaaaaaaaaaaaa", c.Entries[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task PeerTube_UnusablePageStillAdvancesBySourcePosition()
    {
        const string playlist = "https://peertube.example.org/w/p/pl1abcdefghij";
        const string head = "https://peertube.example.org/api/v1/video-playlists/pl1abcdefghij";
        string unusableRows = string.Join(",", Enumerable.Range(0, 50).Select(i => $"{{\"video\":{{\"shortUUID\":\"bad{i}\"}}}}"));
        string firstPage = "{\"total\":51,\"data\":[" + unusableRows + "]}";
        const string lastPage = "{\"total\":51,\"data\":[{\"video\":{\"shortUUID\":\"aaaaaaaaaaaaaaaaaaaaaa\",\"name\":\"Last video\"}}]}";
        var h = new FakeHttpHandler()
            .Add(head, "{\"displayName\":\"My list\",\"videosLength\":51}", "application/json")
            .Add(head + "/videos?start=0&count=50", firstPage, "application/json")
            .Add(head + "/videos?start=50&count=50", lastPage, "application/json");
        using var resolver = T.Resolver(h);

        var snapshot = await new CollectionPager(resolver, maxPages: 3).CollectAsync(new()
        {
            Url = new Uri(playlist),
            Options = new DiscoveryOptions { CollectionIntent = CollectionIntent.CollectionOnly }
        });

        Assert.Single(snapshot.Entries);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaa", snapshot.Entries[0].MediaId);
        Assert.True(snapshot.Truncated); // the 50 skipped rows remain unavailable
        Assert.Equal(CollectionStopReason.SourceIncomplete, snapshot.StopReason);
        Assert.Contains(snapshot.Errors, error => error.Code == MediaErrorCode.PlaylistPartiallyResolved);
        Assert.Equal(2, h.Requests.Count(request => request.Url.AbsolutePath.EndsWith("/videos", StringComparison.Ordinal)));
        Assert.Contains(h.Requests, request => request.Url.Query == "?start=50&count=50");

        var secondPage = await resolver.ResolveAsync(new()
        {
            Url = new Uri(playlist),
            Options = new DiscoveryOptions { CollectionIntent = CollectionIntent.CollectionOnly, PageToken = "50" }
        }, CancellationToken.None);
        Assert.Equal(50, Assert.Single(secondPage.Collection!.Entries).Index);
    }

    // ---------------------------------------------------------------------------------------------- Bandcamp

    [Fact]
    public async Task Bandcamp_TrackPage_ReturnsPublicStreamOnly()
    {
        var h = new FakeHttpHandler().AddFile("https://fixtureband.bandcamp.com/track/song-one", "bandcamp_album.html", "text/html");
        var res = await Resolve(h, "https://fixtureband.bandcamp.com/track/song-one");

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("Song One", item.Title);
        Assert.Equal("Fixture Band", item.Uploader);
        Assert.Equal("Fixture Band", item.Artist);
        Assert.Equal("Fixture Band", item.AlbumArtist);
        Assert.Null(item.Album); // The track page does not identify its album in this source record.
        Assert.Equal(1, item.TrackNumber);
        Assert.Equal("2024-03-12", item.ReleaseDate);
        Assert.Equal(MediaKind.Audio, item.Kind);
        Assert.Equal(TimeSpan.FromSeconds(201.5), item.Duration);
        var rep = Assert.Single(item.Representations);
        Assert.Equal(StreamContent.AudioOnly, rep.Content);
        Assert.Equal("mp3", rep.AudioCodec);
        Assert.Equal(128, rep.BitrateKbps);
        Assert.Equal("https://t4.bcbits.com/stream/abc/mp3-128/1001?p=0&ts=4000000000", rep.Url.AbsoluteUri);
        Assert.Equal("https://f4.bcbits.com/img/a123456_10.jpg", item.Thumbnail!.AbsoluteUri);
    }

    [Fact]
    public async Task Bandcamp_Album_ListsStreamableTracksAndSkipsLockedOnes()
    {
        var h = new FakeHttpHandler().AddFile("https://fixtureband.bandcamp.com/album/fixture-album", "bandcamp_album.html", "text/html");
        var res = await Resolve(h, "https://fixtureband.bandcamp.com/album/fixture-album");

        var c = res.Collection!;
        Assert.Equal(CollectionKind.Album, c.Kind);
        Assert.Equal(2, c.Entries.Count);                     // third track has file:null
        Assert.Equal(3, c.TotalCount);
        Assert.Equal(DiscoveryStatus.Partial, res.Status);
        Assert.False(c.IsComplete);
        Assert.Contains(res.Warnings, warning => warning.Diagnostic.Contains("1 Bandcamp track", StringComparison.Ordinal));
        Assert.Equal("Fixture Album", c.Title);
        Assert.All(c.Entries, e => Assert.NotNull(e.Resolved));
        MediaItem firstTrack = Assert.IsType<MediaItem>(c.Entries[0].Resolved);
        Assert.Equal("Fixture Album", firstTrack.Album);
        Assert.Equal("Fixture Band", firstTrack.Artist);
        Assert.Equal("Fixture Band", firstTrack.AlbumArtist);
        Assert.Equal(1, firstTrack.TrackNumber);
        Assert.Equal("2024-03-12", firstTrack.ReleaseDate);
        Assert.Equal("https://fixtureband.bandcamp.com/track/song-two", c.Entries[1].Url.AbsoluteUri);
    }

    [Fact]
    public async Task Bandcamp_AlbumItemCapIsPartial_AndAllPublicTracksCanBeComplete()
    {
        const string url = "https://fixtureband.bandcamp.com/album/fixture-album";
        var cappedHandler = new FakeHttpHandler().AddFile(url, "bandcamp_album.html", "text/html");
        using (var resolver = T.Resolver(cappedHandler))
        {
            var capped = await resolver.ResolveAsync(new()
            {
                Url = new Uri(url),
                Options = new DiscoveryOptions { MaxCollectionItems = 1 }
            }, CancellationToken.None);

            Assert.Equal(DiscoveryStatus.Partial, capped.Status);
            Assert.Single(capped.Collection!.Entries);
            Assert.Equal(3, capped.Collection.TotalCount);
            Assert.False(capped.Collection.IsComplete);
            Assert.Null(capped.Collection.NextPageToken);
            Assert.Contains(capped.Warnings, warning => warning.Diagnostic.Contains("item limit", StringComparison.Ordinal));
        }

        const string publicData = """
            {"artist":"Fixture Band","id":777,"current":{"title":"Public Album"},"trackinfo":[
              {"track_id":1,"title":"One","duration":60,"file":{"mp3-128":"https://t4.bcbits.com/stream/one"}},
              {"track_id":2,"title":"Two","duration":90,"file":{"mp3-128":"https://t4.bcbits.com/stream/two"}}
            ]}
            """;
        string html = $"<script data-tralbum=\"{System.Net.WebUtility.HtmlEncode(publicData)}\"></script>";
        var publicHandler = new FakeHttpHandler().Add(url, html, "text/html");
        using var publicResolver = T.Resolver(publicHandler);
        var allPublic = await publicResolver.ResolveAsync(new() { Url = new Uri(url) }, CancellationToken.None);

        Assert.Equal(DiscoveryStatus.Success, allPublic.Status);
        Assert.Equal(2, allPublic.Collection!.Entries.Count);
        Assert.Equal(2, allPublic.Collection.TotalCount);
        Assert.True(allPublic.Collection.IsComplete);
        Assert.Empty(allPublic.Warnings);
    }

    // ---------------------------------------------------------------------------------------------- Bilibili

    private static FakeHttpHandler BiliServer() => new FakeHttpHandler()
        .AddFile("https://api.bilibili.com/x/web-interface/view?bvid=BV1xx411c7mD", "bilibili_view.json")
        .AddFile("https://api.bilibili.com/x/player/playurl?bvid=BV1xx411c7mD&cid=279786&fnval=4048&fourk=1", "bilibili_playurl.json")
        .AddFile("https://api.bilibili.com/x/player/playurl?bvid=BV1xx411c7mD&cid=279787&fnval=4048&fourk=1", "bilibili_playurl.json")
        .AddMedia("https://upos.bilivideo-fixture.example/v80.m4s?deadline=4000000000")
        .AddMedia("https://upos.bilivideo-fixture.example/v64.m4s?deadline=4000000000")
        .AddMedia("https://upos.bilivideo-fixture.example/v125.m4s")
        .AddMedia("https://upos.bilivideo-fixture.example/a192.m4s", "audio/mp4")
        .AddMedia("https://upos.bilivideo-fixture.example/a64.m4s", "audio/mp4");

    [Theory]
    [InlineData("dead-quality", true)]
    [InlineData("dead-audio", false)]
    [InlineData("wrong-part", false)]
    public async Task Bilibili_OffersOnlyReachableTracksFromTheRequestedPart(string mode, bool success)
    {
        const string page = "https://www.bilibili.com/video/BV1xx411c7mD";
        const string cdn = "https://upos.bilivideo-fixture.example/";
        var h = BiliServer();
        if (mode == "wrong-part")
            h.Add("https://api.bilibili.com/x/player/playurl?bvid=BV1xx411c7mD&cid=279786&fnval=4048&fourk=1",
                Fixture.Load("bilibili_playurl.json").Replace("\"data\": {", "\"data\": { \"cid\": 279787,"), "application/json");
        else if (mode == "dead-audio")
        {
            h.Add(cdn + "a192.m4s", "denied", status: 403);
            h.Add(cdn + "a64.m4s", "missing", status: 404);
        }
        else h.Add(cdn + "v125.m4s", "gone", status: 404);
        var result = await Resolve(h, page);
        Assert.Equal(success, result.IsSuccess);
        if (success)
        {
            Assert.DoesNotContain(result.Item!.Representations, r => r.Height == 2160);
            Assert.Contains(result.Item.Representations, r => r.HasVideo);
            Assert.Contains(result.Item.Representations, r => r.HasAudio);
        }
        if (mode == "wrong-part") Assert.DoesNotContain(h.Requests, r => r.Url.Host == "upos.bilivideo-fixture.example");
    }

    [Fact]
    public async Task Bilibili_DashStreams_CarryRefererHdrAndExpiry()
    {
        var res = await Resolve(BiliServer(), "https://www.bilibili.com/video/BV1xx411c7mD");
        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;

        Assert.Equal("BV1xx411c7mD_p1", item.MediaId);
        Assert.Equal("Fixture Bilibili video - Part 1", item.Title);
        Assert.Equal(3, item.Representations.Count(r => r.Content == StreamContent.VideoOnly));
        Assert.Equal(2, item.Representations.Count(r => r.Content == StreamContent.AudioOnly));
        Assert.Contains(item.Representations, r => r.Height == 2160 && r.Hdr == HdrKind.Hdr10 && r.VideoCodec == "h265");
        Assert.All(item.Representations, r => Assert.Equal("https://www.bilibili.com/", r.Context.Referer));
        Assert.NotNull(item.EarliestExpiry);
        Assert.Equal(CollectionKind.Playlist, item.Related!.Kind);

        var best = FormatSelector.Select(item, FormatPreferences.BestQuality).Selection!;
        Assert.Equal(2160, best.Video!.Height);
        Assert.Equal(192, best.Audio!.BitrateKbps);
        Assert.True(best.NeedsMuxing);
    }

    [Fact]
    public async Task Bilibili_VerifiedRangeFacts_EnableNativeTrackPlanning()
    {
        var h = BiliServer();
        string[] paths = ["v80.m4s?deadline=4000000000", "v64.m4s?deadline=4000000000",
            "v125.m4s", "a192.m4s", "a64.m4s"];
        foreach (string path in paths)
            h.Add("https://upos.bilivideo-fixture.example/" + path, new string('x', 4096), "video/mp4",
                headers: new Dictionary<string, string> { ["ETag"] = "\"fixture\"" });
        var result = await Resolve(h, "https://www.bilibili.com/video/BV1xx411c7mD");
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.All(result.Item!.Representations, representation =>
        {
            Assert.Equal(4096, representation.FileSize);
            Assert.False(representation.FileSizeIsEstimate);
            Assert.NotNull(representation.ResourceETag);
            Assert.NotNull(representation.ContentIdentity);
            Assert.NotNull(representation.ResourceUrlSha256);
        });
        Assert.All(h.Requests.Where(request => request.Url.Host == "upos.bilivideo-fixture.example"),
            request => Assert.Equal("https://www.bilibili.com/", request.Headers["Referer"]));
    }

    [Fact]
    public async Task Bilibili_PageParameterSelectsThePart_AndCollectionIntentListsParts()
    {
        var part2 = await Resolve(BiliServer(), "https://www.bilibili.com/video/BV1xx411c7mD?p=2");
        Assert.Equal("BV1xx411c7mD_p2", part2.Item!.MediaId);
        Assert.EndsWith("Part 2", part2.Item.Title);

        var parts = await Resolve(BiliServer(), "https://www.bilibili.com/video/BV1xx411c7mD", CollectionIntent.CollectionOnly);
        Assert.Equal(2, parts.Collection!.Entries.Count);
        Assert.Equal("https://www.bilibili.com/video/BV1xx411c7mD?p=2", parts.Collection.Entries[1].Url.AbsoluteUri);
    }

    [Fact]
    public async Task Bilibili_ApiErrorsAreTyped()
    {
        var h = new FakeHttpHandler().Add("https://api.bilibili.com/x/web-interface/view?bvid=BV1xx411c7mD",
            "{\"code\":-404,\"message\":\"not found\"}", "application/json");
        Assert.Equal(MediaErrorCode.VideoUnavailable, (await Resolve(h, "https://www.bilibili.com/video/BV1xx411c7mD")).Error!.Code);

        var blocked = new FakeHttpHandler().Add("https://api.bilibili.com/x/web-interface/view?bvid=BV1xx411c7mD",
            "{\"code\":-352,\"message\":\"risk control\"}", "application/json");
        Assert.Equal(MediaErrorCode.RateLimited, (await Resolve(blocked, "https://www.bilibili.com/video/BV1xx411c7mD")).Error!.Code);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task Bilibili_UsesExactWatchStateAndNeverReusesTheWrongPart(int part, bool exactPart)
    {
        const string page = "https://www.bilibili.com/video/BV1xx411c7mD";
        string url = part == 1 ? page : page + "?p=2";
        using var view = JsonDocument.Parse(Fixture.Load("bilibili_view.json"));
        string state = JsonSerializer.Serialize(new { videoData = view.RootElement.GetProperty("data") });
        string play = Fixture.Load("bilibili_playurl.json");
        if (exactPart) play = play.Replace("\"data\": {", "\"data\": { \"cid\": 279787,");
        var handler = BiliServer().Add(url, "<script>window.__INITIAL_STATE__=" + state
            + ";window.__playinfo__=" + play + ";</script>");
        var result = await Resolve(handler, url);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("BV1xx411c7mD_p" + part, result.Item!.MediaId);
        Assert.Equal(0, handler.Count("/x/web-interface/view"));
        Assert.Equal(part == 2 && !exactPart ? 1 : 0, handler.Count("/x/player/playurl"));
        if (part == 2 && !exactPart)
            Assert.Equal(1, handler.Count("cid=279787"));
    }

    [Fact]
    public async Task Bilibili_WatchAccessRefusalStopsAndWrongProgramIsNotPublished()
    {
        const string page = "https://www.bilibili.com/video/BV1xx411c7mD";
        var blocked = BiliServer().Add(page, "browser verification required", status: 412);
        var denied = await Resolve(blocked, page);
        Assert.Equal(MediaErrorCode.BrowserContextRequired, denied.Error!.Code);
        Assert.Single(blocked.Requests);

        var wrong = BiliServer().Add(page, "<script>window.__INITIAL_STATE__={\"videoData\":{\"bvid\":\"BV1xx411c7mE\"}};</script>");
        var result = await Resolve(wrong, page);
        Assert.False(result.IsSuccess);
        Assert.Equal(0, wrong.Count("/x/player/playurl"));
    }

    [Fact]
    public async Task Bilibili_KeepsExactBrowserApiAndMediaCredentials()
    {
        const string page = "https://www.bilibili.com/video/BV1xx411c7mD";
        const string api = "https://api.bilibili.com/x/web-interface/view";
        const string media = "https://upos.bilivideo-fixture.example/v80.m4s";
        var handler = BiliServer().Add(page, "<html>public watch document</html>");
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(page),
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page,
                Authorization = new BrowserAuthorization
                {
                    Origin = "https://www.bilibili.com", ConsentGranted = true, CookieHeader = "page=fixture",
                    HostCookies = new() { [api] = "api=fixture", [media] = "media=fixture" }
                }
            }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("page=fixture", Assert.Single(handler.Requests, req => req.Url.AbsoluteUri == page).Headers["Cookie"]);
        Assert.Equal("api=fixture", Assert.Single(handler.Requests, req => req.Url.AbsolutePath == "/x/web-interface/view").Headers["Cookie"]);
        Assert.False(Assert.Single(handler.Requests, req => req.Url.AbsolutePath == "/x/player/playurl").Headers.ContainsKey("Cookie"));
        var track = Assert.Single(result.Item!.Representations, r => r.Url.GetLeftPart(UriPartial.Path) == media);
        Assert.Equal("media=fixture", track.Context.CookieFor(track.Url));
        Assert.Null(track.Context.CookieFor(new Uri("https://upos.bilivideo-fixture.example/other.m4s")));
    }

    [Fact]
    public async Task Bilibili_BackupUrlFallback_SelectsWorkingMirrorAndForwardsUserAgent()
    {
        string playurl = """
        {
          "code": 0,
          "data": {
            "dash": {
              "duration": 212,
              "video": [
                {
                  "id": 80,
                  "baseUrl": "https://upos-dead.bilivideo-fixture.example/v80.m4s",
                  "backupUrl": ["https://upos-mirror.bilivideo-fixture.example/v80.m4s"],
                  "bandwidth": 2500000, "codecs": "avc1.640032", "width": 1920, "height": 1080
                }
              ],
              "audio": [
                {
                  "id": 30280,
                  "baseUrl": "https://upos-dead.bilivideo-fixture.example/a192.m4s",
                  "backupUrl": ["https://upos-mirror.bilivideo-fixture.example/a192.m4s"],
                  "bandwidth": 192000, "codecs": "mp4a.40.2"
                }
              ]
            }
          }
        }
        """;
        var h = new FakeHttpHandler()
            .AddFile("https://api.bilibili.com/x/web-interface/view?bvid=BV1xx411c7mD", "bilibili_view.json")
            .Add("https://api.bilibili.com/x/player/playurl?bvid=BV1xx411c7mD&cid=279786&fnval=4048&fourk=1", playurl, "application/json")
            .Add("https://upos-dead.bilivideo-fixture.example/v80.m4s", "", "text/plain", 403)
            .Add("https://upos-dead.bilivideo-fixture.example/a192.m4s", "", "text/plain", 403)
            .Add("https://upos-mirror.bilivideo-fixture.example/v80.m4s", new string('v', 2048), "video/mp4",
                headers: new Dictionary<string, string> { ["ETag"] = "\"v-mirror\"" })
            .Add("https://upos-mirror.bilivideo-fixture.example/a192.m4s", new string('a', 1024), "audio/mp4",
                headers: new Dictionary<string, string> { ["ETag"] = "\"a-mirror\"" });

        var result = await Resolve(h, "https://www.bilibili.com/video/BV1xx411c7mD");
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var video = Assert.Single(result.Item!.Representations, r => r.Content == StreamContent.VideoOnly);
        var audio = Assert.Single(result.Item!.Representations, r => r.Content == StreamContent.AudioOnly);
        Assert.Equal("https://upos-mirror.bilivideo-fixture.example/v80.m4s", video.Url.AbsoluteUri);
        Assert.Equal(2048, video.FileSize);
        Assert.Equal("https://upos-mirror.bilivideo-fixture.example/a192.m4s", audio.Url.AbsoluteUri);
        Assert.Equal(1024, audio.FileSize);
        Assert.All(h.Requests, req => Assert.True(req.Headers.ContainsKey("User-Agent")));
    }

    // ---------------------------------------------------------------------------------------------- YouTube

    private const string MixUrl = "https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1&pp=oAcB";

    private const string PlayerApi = "https://www.youtube.com/youtubei/v1/player?prettyPrint=false";

    private static readonly long YtExpiry = DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeSeconds();
    private static string YtMediaUrl(int itag, long size) => $"https://rr1---sn-fixture.googlevideo.com/videoplayback?expire={YtExpiry}&itag={itag}&clen={size}";

    private static string YtFormat(int itag, string mime, long size, int? height = null, string extra = "", string? url = null) =>
        $"{{\"itag\":{itag},\"url\":\"{url ?? YtMediaUrl(itag, size)}\",\"mimeType\":\"{mime.Replace("\"", "\\\"")}\",\"contentLength\":\"{size}\",\"lastModified\":\"170000000000000{itag % 10}\""
        + (height is null ? "" : $",\"height\":{height},\"width\":{height * 16 / 9},\"fps\":30") + extra + "}";

    /// <summary>InnerTube player answer (visionOS strategy): 5 usable formats, one ciphered, one carrying the n challenge.</summary>
    private static readonly string YtApiPlayer =
        "{\"playabilityStatus\":{\"status\":\"OK\"},\"videoDetails\":{\"videoId\":\"EK3tCffac5k\",\"title\":\"Fixture Video\",\"lengthSeconds\":\"212\",\"author\":\"Fixture Channel\"},\"streamingData\":{\"adaptiveFormats\":["
        + string.Join(",",
            YtFormat(401, "video/mp4; codecs=\"av01.0.12M.08\"", 900, 2160),
            YtFormat(137, "video/mp4; codecs=\"avc1.640028\"", 800, 1080),
            YtFormat(248, "video/webm; codecs=\"vp9\"", 700, 1080),
            YtFormat(140, "audio/mp4; codecs=\"mp4a.40.2\"", 300, extra: ",\"audioChannels\":2,\"audioSampleRate\":\"44100\""),
            YtFormat(251, "audio/webm; codecs=\"opus\"", 250, extra: ",\"audioChannels\":2,\"audioSampleRate\":\"48000\""),
            "{\"itag\":299,\"signatureCipher\":\"s=abc&url=https%3A%2F%2Fexample.com\",\"mimeType\":\"video/mp4; codecs=\\\"avc1.64002a\\\"\",\"height\":1080}",
            YtFormat(136, "video/mp4; codecs=\"avc1.4d401f\"", 600, 720, url: "https://rr1---sn-fixture.googlevideo.com/videoplayback?expire=4102444800&itag=136&n=abcdef"))
        + "]}}";

    private static FakeHttpHandler YtServer()
    {
        var h = new FakeHttpHandler()
            .AddFile("https://www.youtube.com/watch?v=EK3tCffac5k", "youtube_watch.html", "text/html")
            .Add(PlayerApi, YtApiPlayer, "application/json");
        foreach (var (itag, size) in new[] { (401, 900L), (137, 800L), (248, 700L), (140, 300L), (251, 250L) })
            h.AddMedia(YtMediaUrl(itag, size), "video/mp4", (int)size);
        return h;
    }

    private static string YtPage(string playerJson) => "<html><script>var ytInitialPlayerResponse = " + playerJson + ";</script></html>";

    [Fact]
    public async Task YouTube_MixUrl_ResolvesTheCurrentVideoOnly_AndHintsAtADynamicMix()
    {
        var h = YtServer();
        var res = await Resolve(h, MixUrl);

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal(1, h.Count("watch?v=EK3tCffac5k"));                    // the watch page is fetched once
        Assert.DoesNotContain(h.Requests, r => r.Url.AbsoluteUri.Contains("list=") || r.Url.AbsolutePath.EndsWith("/browse")); // the mix is NOT enumerated
        Assert.Equal("EK3tCffac5k", item.MediaId);
        Assert.Equal("Fixture Video", item.Title);
        Assert.Equal(TimeSpan.FromSeconds(212), item.Duration);
        Assert.NotNull(item.Related);
        Assert.Equal(CollectionKind.DynamicMix, item.Related!.Kind);
        Assert.True(item.Related.IsDynamic);
        Assert.Equal("RDEK3tCffac5k", item.Related.Id);
        Assert.Contains("start_radio=1", item.Related.Url.Query);

        Assert.Equal(5, item.Representations.Count);                        // ciphered and n-challenge formats omitted, not faked
        Assert.DoesNotContain(item.Representations, r => r.Id is "yt-299" or "yt-136");
        Assert.Contains(res.Notes, n => n.Contains("signature"));
        Assert.Contains(res.Notes, n => n.Contains("throttl"));
        Assert.Contains(res.Notes, n => n.Contains("'visionos'"));
        Assert.All(item.Representations, r => Assert.StartsWith("youtube:EK3tCffac5k:", r.ContentIdentity));
        Assert.Equal(4, item.Chapters.Count);
        Assert.Equal(TimeSpan.FromSeconds(212), item.Chapters[^1].End);
        Assert.Equal(2, item.Subtitles.Count);
        Assert.Contains(item.Subtitles, s => s.IsAutoGenerated && s.Url.AbsoluteUri.EndsWith("&fmt=vtt"));
        Assert.NotNull(item.EarliestExpiry);
    }

    [Fact]
    public async Task YouTube_DefaultMenu_OffersBestBalancedSmallestAndAudio()
    {
        var item = (await Resolve(YtServer(), "https://youtu.be/EK3tCffac5k")).Item!;
        var menu = QualityMenuBuilder.BuildDefault(item);
        Assert.Contains(menu, m => m.Kind == QualityOptionKind.BestWithAudio && m.Selection.Video!.Height == 2160);
        Assert.Contains(menu, m => m.Kind == QualityOptionKind.Balanced && m.Selection.Video!.Height == 1080);
        Assert.Contains(menu, m => m.Kind == QualityOptionKind.AudioOnly);
        Assert.All(menu.Where(m => m.Selection.Audio is not null && m.Selection.Video is not null), m => Assert.True(m.Selection.NeedsMuxing));
    }

    [Fact]
    public async Task YouTube_MixWithCollectionIntent_IsASnapshotNeverAFixedPlaylist()
    {
        const string next = """
            {"contents":{"twoColumnWatchNextResults":{"playlist":{"playlist":{"title":"Mix - Fixture","contents":[
              {"playlistPanelVideoRenderer":{"videoId":"DDDDDDDDDDD","title":{"simpleText":"Related two"},"lengthText":{"simpleText":"1:01:01"}}},
              {"playlistPanelVideoRenderer":{"videoId":"EEEEEEEEEEE","title":{"simpleText":"Related three"},"lengthText":{"simpleText":"2:03"}}}
            ]}}}}}
            """;
        var h = new FakeHttpHandler()
            .AddFile("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1", "youtube_mix.html", "text/html")
            .Add("https://www.youtube.com/youtubei/v1/next?prettyPrint=false", next, "application/json");
        var res = await Resolve(h, MixUrl, CollectionIntent.CollectionOnly);

        Assert.True(res.Status == DiscoveryStatus.Partial,
            res.Error?.Diagnostic ?? string.Join("; ", res.Warnings.Select(w => w.Diagnostic)));
        var c = res.Collection!;
        Assert.True(c.IsDynamic);
        Assert.False(c.IsComplete);
        Assert.Null(c.TotalCount);
        Assert.Equal(CollectionKind.DynamicMix, c.Kind);
        Assert.Equal("Mix - Fixture", c.Title);
        Assert.Equal(["EK3tCffac5k", "CCCCCCCCCCC", "DDDDDDDDDDD", "EEEEEEEEEEE"], c.Entries.Select(e => e.MediaId));
        Assert.Equal(TimeSpan.FromSeconds(3661), c.Entries[2].Duration);
        Assert.Equal(TimeSpan.FromSeconds(123), c.Entries[3].Duration);
        var requests = h.Requests.Where(r => r.Url.AbsolutePath.EndsWith("/next", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, requests.Count); // one page adds the fourth item; one terminal response confirms there are no more
        Assert.All(requests, request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("1", request.Headers["X-YouTube-Client-Name"]);
        });
        using var body = JsonDocument.Parse(requests[0].Body!);
        Assert.Equal("RDEK3tCffac5k", body.RootElement.GetProperty("playlistId").GetString());
        Assert.Equal("DDDDDDDDDDD", body.RootElement.GetProperty("videoId").GetString());
        Assert.Equal(3, body.RootElement.GetProperty("index").GetInt32());
        Assert.Equal("OAE%3D", body.RootElement.GetProperty("params").GetString());
        Assert.Contains(res.Warnings, w => w.Code == MediaErrorCode.PlaylistPartiallyResolved);
    }

    [Theory]
    [InlineData("RDwrong123", false)]
    [InlineData("RDEK3tCffac5k", true)]
    public async Task YouTube_MixRejectsWrongPanelAndIgnoresUnrelatedPlaylist(string declared, bool success)
    {
        const string watch = "https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1";
        string html = """
            <script>var ytInitialData = {"contents":{"twoColumnWatchNextResults":{"playlist":{"playlist":{
            "title":"Exact Mix","playlistId":"DECLARED","contents":[
            {"playlistPanelVideoRenderer":{"videoId":"EK3tCffac5k"}},
            {"lockupViewModel":{"contentId":"CCCCCCCCCCC","contentType":"LOCKUP_CONTENT_TYPE_VIDEO"}},
            {"playlistPanelVideoRenderer":{"videoId":"DDDDDDDDDDD"}}
            ]}}}},"unrelated":{"playlist":{"title":"Wrong","contents":[{"playlistPanelVideoRenderer":{"videoId":"AAAAAAAAAAA"}}]}}};</script>
            """.Replace("DECLARED", declared, StringComparison.Ordinal);
        var h = new FakeHttpHandler().Add(watch, html);
        var result = await Resolve(h, MixUrl, CollectionIntent.CollectionOnly);
        Assert.Equal(success, result.IsSuccess);
        if (success)
        {
            Assert.Equal("Exact Mix", result.Collection!.Title);
            Assert.Equal(["EK3tCffac5k","CCCCCCCCCCC","DDDDDDDDDDD"], result.Collection.Entries.Select(e => e.MediaId));
        }
    }

    [Fact]
    public async Task YouTube_MixContinuationFailureKeepsTheWatchPageSnapshot()
    {
        var h = new FakeHttpHandler()
            .AddFile("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1", "youtube_mix.html", "text/html");
        var res = await Resolve(h, MixUrl, CollectionIntent.CollectionOnly);

        Assert.Equal(DiscoveryStatus.Partial, res.Status);
        Assert.Equal(3, res.Collection!.Entries.Count);
        Assert.Contains(res.Warnings, warning => warning.Diagnostic.Contains("HTTP 404", StringComparison.Ordinal));
        Assert.Contains(res.Warnings, warning => warning.Diagnostic.Contains("snapshot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task YouTube_MixPagingStopsAtTheConfiguredPageLimit()
    {
        const string next = """
            {"contents":{"twoColumnWatchNextResults":{"playlist":{"playlist":{"contents":[
              {"playlistPanelVideoRenderer":{"videoId":"DDDDDDDDDDD"}},
              {"playlistPanelVideoRenderer":{"videoId":"EEEEEEEEEEE"}}
            ]}}}}}
            """;
        var h = new FakeHttpHandler()
            .AddFile("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1", "youtube_mix.html", "text/html")
            .Add("https://www.youtube.com/youtubei/v1/next?prettyPrint=false", next, "application/json");
        using var resolver = new DefaultMediaResolver(new ResolverOptions { MaxCollectionPages = 1 }, h);
        var res = await resolver.ResolveAsync(new()
        {
            Url = new(MixUrl), Options = new DiscoveryOptions { CollectionIntent = CollectionIntent.CollectionOnly }
        }, CancellationToken.None);

        Assert.Equal(DiscoveryStatus.Partial, res.Status);
        Assert.Equal(4, res.Collection!.Entries.Count);
        Assert.Single(h.Requests, request => request.Url.AbsolutePath.EndsWith("/next", StringComparison.Ordinal));
        Assert.Contains(res.Warnings, warning => warning.Diagnostic.Contains("configured page limit", StringComparison.Ordinal));
    }

    [Fact]
    public async Task YouTube_Playlist_PreservesOccurrencesAndAdmitsItIsOnlyTheFirstPage()
    {
        var h = new FakeHttpHandler().AddFile("https://www.youtube.com/playlist?list=PLabc123", "youtube_playlist.html", "text/html");
        var res = await Resolve(h, "https://www.youtube.com/playlist?list=PLabc123");

        Assert.Equal(DiscoveryStatus.Partial, res.Status);
        var c = res.Collection!;
        Assert.Equal("Fixture Playlist", c.Title);
        Assert.Equal(["AAAAAAAAAAA", "BBBBBBBBBBB", "AAAAAAAAAAA"], c.Entries.Select(e => e.MediaId));
        Assert.False(c.IsComplete);
        Assert.Null(c.NextPageToken);
        Assert.Equal(CollectionKind.Playlist, c.Kind);
        Assert.Equal("https://www.youtube.com/watch?v=AAAAAAAAAAA", c.Entries[0].Url.AbsoluteUri);   // entry URL carries no list: single-item intent
    }

    [Theory]
    [InlineData("https://youtu.be/EK3tCffac5k", "EK3tCffac5k")]
    [InlineData("https://www.youtube.com/shorts/EK3tCffac5k", "EK3tCffac5k")]
    [InlineData("https://m.youtube.com/watch?v=EK3tCffac5k&t=10s", "EK3tCffac5k")]
    [InlineData("https://www.youtube.com/embed/EK3tCffac5k", "EK3tCffac5k")]
    [InlineData("https://www.youtube.com/live/EK3tCffac5k", "EK3tCffac5k")]
    public void YouTube_UrlForms(string url, string id) => Assert.Equal(id, YouTubeAdapter.Parse(new Uri(url))!.VideoId);

    [Theory]
    [InlineData("https://www.youtube.com/@somechannel")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://www.youtube.com/")]
    public void YouTube_NonVideoUrls_AreNotParsed(string url) => Assert.Null(YouTubeAdapter.Parse(new Uri(url)));

    [Fact]
    public void YouTube_MixDetection()
    {
        Assert.True(YouTubeAdapter.Parse(new Uri(MixUrl))!.IsDynamicMix);
        Assert.True(YouTubeAdapter.Parse(new Uri("https://www.youtube.com/watch?v=EK3tCffac5k&list=PLabc123&start_radio=1"))!.IsDynamicMix);
        Assert.True(YouTubeAdapter.Parse(new Uri("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDMM"))!.IsDynamicMix);
        Assert.False(YouTubeAdapter.Parse(new Uri("https://www.youtube.com/watch?v=EK3tCffac5k&list=PLabc123"))!.IsDynamicMix);
        Assert.False(YouTubeAdapter.Parse(new Uri("https://www.youtube.com/playlist?list=RDCLAK5uy_abc"))!.IsDynamicMix);
    }

    [Fact]
    public async Task YouTube_ChannelUrl_IsAnHonestInvalidInputError()
    {
        var res = await Resolve(new FakeHttpHandler(), "https://www.youtube.com/@somechannel");
        Assert.Equal(MediaErrorCode.InvalidInput, res.Error!.Code);
    }

    [Fact]
    public async Task YouTube_BotCheck_AsksForBrowserContext_NotForAWorkaround()
    {
        var page = YtPage("{\"playabilityStatus\":{\"status\":\"LOGIN_REQUIRED\",\"reason\":\"Sign in to confirm you're not a bot\"}}");
        var res = await Resolve(new FakeHttpHandler().Add("https://www.youtube.com/watch?v=EK3tCffac5k", page), "https://www.youtube.com/watch?v=EK3tCffac5k");
        Assert.Equal(MediaErrorCode.BrowserContextRequired, res.Error!.Code);
        Assert.True(res.NeedsBrowserContext);
        Assert.False(res.Error.IsRetryable);
    }

    [Fact]
    public async Task YouTube_OnlyCipheredFormats_AreNotPassedOffAsDownloadable()
    {
        var page = YtPage("{\"playabilityStatus\":{\"status\":\"OK\"},\"streamingData\":{\"formats\":[{\"itag\":18,\"signatureCipher\":\"s=a&url=x\",\"mimeType\":\"video/mp4; codecs=\\\"avc1.42001E, mp4a.40.2\\\"\"}]},\"videoDetails\":{\"videoId\":\"EK3tCffac5k\",\"title\":\"t\"}}");
        var res = await Resolve(new FakeHttpHandler().Add("https://www.youtube.com/watch?v=EK3tCffac5k", page), "https://www.youtube.com/watch?v=EK3tCffac5k");
        Assert.False(res.IsSuccess);
        Assert.Equal(MediaErrorCode.BrowserContextRequired, res.Error!.Code);
        Assert.Contains("signatureCipher", res.Error.Diagnostic);
    }

    [Theory]
    [InlineData("{\"playabilityStatus\":{\"status\":\"ERROR\",\"reason\":\"Video unavailable\"}}", MediaErrorCode.VideoUnavailable)]
    [InlineData("{\"playabilityStatus\":{\"status\":\"UNPLAYABLE\",\"reason\":\"The uploader has not made this video available in your country\"}}", MediaErrorCode.RegionRestricted)]
    [InlineData("{\"playabilityStatus\":{\"status\":\"LOGIN_REQUIRED\",\"reason\":\"This video is private\"}}", MediaErrorCode.LoginRequired)]
    [InlineData("{\"playabilityStatus\":{\"status\":\"LIVE_STREAM_OFFLINE\",\"reason\":\"Offline\"}}", MediaErrorCode.LiveStreamNotSupported)]
    public async Task YouTube_PlayabilityStatuses_MapToTypedErrors(string player, MediaErrorCode expected)
    {
        var h = new FakeHttpHandler().Add("https://www.youtube.com/watch?v=EK3tCffac5k", YtPage(player));
        var res = await Resolve(h, "https://www.youtube.com/watch?v=EK3tCffac5k");
        Assert.Equal(expected, res.Error!.Code);
    }

    [Fact]
    public async Task YouTube_DrmFormats_AreReportedAsDrm()
    {
        var page = YtPage("{\"playabilityStatus\":{\"status\":\"OK\"},\"streamingData\":{\"adaptiveFormats\":[{\"itag\":1,\"url\":\"https://r.example.com/v\",\"drmFamilies\":[\"WIDEVINE\"],\"mimeType\":\"video/mp4; codecs=\\\"avc1.4d401e\\\"\"}]},\"videoDetails\":{\"videoId\":\"EK3tCffac5k\",\"title\":\"t\"}}");
        var res = await Resolve(new FakeHttpHandler().Add("https://www.youtube.com/watch?v=EK3tCffac5k", page), "https://www.youtube.com/watch?v=EK3tCffac5k");
        Assert.Equal(MediaErrorCode.DrmProtected, res.Error!.Code);
    }

    // ---------------------------------------------------------------------------------------------- TikTok

    private const string TikTokUrl = "https://www.tiktok.com/@fixtureuser/video/7234567890123456789";
    private const string TikTokCdn = "https://v16.tiktokcdn-fixture.example/";

    private static FakeHttpHandler AddTikTokMedia(FakeHttpHandler handler) => handler
        .AddMedia(TikTokCdn + "h264_540.mp4?expire=4000000000", length: 1700)
        .AddMedia(TikTokCdn + "h265_720.mp4?expire=4000000000", length: 2800)
        .AddMedia(TikTokCdn + "play.mp4");

    [Theory]
    [InlineData("7234567890123456789", true)]
    [InlineData("7234567890123456780", false)]
    public async Task TikTok_EmbedRequiresTheRequestedVideo(string id, bool expectedSuccess)
    {
        string url = $"https://www.tiktok.com/embed/v2/{id}";
        var handler = AddTikTokMedia(new FakeHttpHandler().Add(url, Fixture.Load("tiktok_page.html"), "text/html"));
        var result = await Resolve(handler, url);

        Assert.Equal(expectedSuccess, result.IsSuccess);
        if (expectedSuccess)
            Assert.Equal(id, result.Item!.MediaId);
        else
            Assert.Equal(MediaErrorCode.NoDownloadableMedia, result.Error!.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TikTok_ExpiredEmbedRefreshesOnlyTheSameCanonicalPost(bool sameIdentity)
    {
        const string embed = "https://www.tiktok.com/embed/v2/7234567890123456789";
        string fresh = Fixture.Load("tiktok_page.html");
        string expired = fresh.Replace("expire=4000000000", "expire=1500000000")
            .Replace("play.mp4", "play.mp4?expire=1500000000");
        var handler = AddTikTokMedia(new FakeHttpHandler()
            .Add(embed, expired, "text/html")
            .Add(TikTokUrl, sameIdentity ? fresh : fresh.Replace("7234567890123456789", "7234567890123456780"), "text/html"));
        var result = await Resolve(handler, embed);
        Assert.Equal(sameIdentity, result.IsSuccess);
        Assert.Equal(1, handler.Count("/embed/v2/"));
        Assert.Equal(1, handler.Count("/@fixtureuser/video/"));
        if (sameIdentity)
            Assert.Equal("7234567890123456789", result.Item!.MediaId);
        else
            Assert.Equal(MediaErrorCode.NoDownloadableMedia, result.Error!.Code);
    }

    [Fact]
    public async Task TikTok_AStaleFirstLayoutDoesNotHideAnExactLaterLayout()
    {
        string stale = Fixture.Load("tiktok_page.html").Replace("7234567890123456789", "7234567890123456780");
        string exact = """
            <script id="__NEXT_DATA__" type="application/json">{"props":{"pageProps":{"statusCode":0,"itemInfo":{"itemStruct":{"id":"7234567890123456789","desc":"exact post","author":{"uniqueId":"fixtureuser"},"video":{"duration":15,"height":1024,"width":576,"playAddr":"https://v16.tiktokcdn-fixture.example/play.mp4"}}}}}}</script>
            """;
        var handler = AddTikTokMedia(new FakeHttpHandler().Add(TikTokUrl, stale.Replace("</body>", exact + "</body>"), "text/html"));
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess);
        Assert.Equal("7234567890123456789", result.Item!.MediaId);
        Assert.Equal(0, handler.Count("/embed/v2/"));
    }

    [Theory]
    [InlineData("missing", true)]
    [InlineData("challenge", false)]
    [InlineData("wrong-embed", false)]
    public async Task TikTok_RecoversMissingPublicLayoutOnceWithoutBypassingChallenge(string mode, bool success)
    {
        const string embed = "https://www.tiktok.com/embed/v2/7234567890123456789";
        string fresh = Fixture.Load("tiktok_page.html");
        var handler = AddTikTokMedia(new FakeHttpHandler()
            .Add(TikTokUrl, mode == "challenge" ? "<html>captcha</html>" : "<html>Unrecognized public layout</html>", "text/html")
            .Add(embed, mode == "wrong-embed" ? fresh.Replace("7234567890123456789", "7234567890123456780") : fresh, "text/html"));
        var result = await Resolve(handler, TikTokUrl);
        Assert.Equal(success, result.IsSuccess);
        Assert.Equal(mode == "challenge" ? 0 : 1, handler.Count("/embed/v2/"));
        Assert.Equal(1, handler.Count("/@fixtureuser/video/"));
        if (success) Assert.Equal("7234567890123456789", result.Item!.MediaId);
    }

    [Fact]
    public async Task TikTok_RejectsUnverifiedSliceThatContradictsDeclaredExtent()
    {
        string page = Fixture.Load("tiktok_page.html").Replace("\"DataSize\":\"1700\"", "\"DataSize\":\"1700000\"");
        var handler = AddTikTokMedia(new FakeHttpHandler().Add(TikTokUrl, page, "text/html"));
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.DoesNotContain(result.Item!.Representations, r => r.Url.AbsoluteUri.Contains("h264_540.mp4"));
        Assert.Contains(result.Item.Representations, r => r.Url.AbsoluteUri.Contains("h265_720.mp4"));
    }

    [Fact]
    public async Task TikTok_ReturnsQualitiesWithoutLeakingHostOnlyCookiesToCdn()
    {
        var h = AddTikTokMedia(new FakeHttpHandler().Add(TikTokUrl, Fixture.Load("tiktok_page.html"), "text/html",
            headers: new() { ["Set-Cookie"] = "tt_chain_token=abc; Path=/; HttpOnly" }));
        var res = await Resolve(h, TikTokUrl);

        Assert.True(res.IsSuccess, res.Error?.Diagnostic);
        var item = res.Item!;
        Assert.Equal("7234567890123456789", item.MediaId);
        Assert.Equal("fixtureuser", item.Uploader);
        Assert.Equal(TimeSpan.FromSeconds(15), item.Duration);
        Assert.Equal(3, item.Representations.Count);
        Assert.Contains(item.Representations, r => r.VideoCodec == "h265" && r.Height == 1280 && r.FileSize == 2800 && !r.FileSizeIsEstimate);
        var ctx = item.Representations[0].Context;
        Assert.Null(ctx.CookieHeader);
        Assert.Equal(item.Representations[0].Url.Host, Assert.Single(ctx.CredentialHosts));
        Assert.Equal(item.Representations[0].Url.GetLeftPart(UriPartial.Authority), ctx.CredentialOrigin!.GetLeftPart(UriPartial.Authority));
        Assert.False(ctx.MayForwardCredentialsTo(new Uri("https://evil.example.net/")));
    }

    [Fact]
    public async Task TikTok_CaptchaPhotoPostAndMissingVideo_AreTyped()
    {
        var captcha = new FakeHttpHandler().Add(TikTokUrl, "<html>Please solve the captcha</html>");
        Assert.Equal(MediaErrorCode.BrowserContextRequired, (await Resolve(captcha, TikTokUrl)).Error!.Code);

        string page(string inner) => "<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\" type=\"application/json\">" +
            "{\"__DEFAULT_SCOPE__\":{\"webapp.video-detail\":" + inner + "}}</script>";

        var photo = new FakeHttpHandler().Add(TikTokUrl, page("{\"statusCode\":0,\"itemInfo\":{\"itemStruct\":{\"id\":\"1\",\"imagePost\":{\"images\":[]}}}}"));
        Assert.Equal(MediaErrorCode.NoDownloadableMedia, (await Resolve(photo, TikTokUrl)).Error!.Code);

        // An unrecognised non-zero status stays a plain unavailable verdict. 10216 is a private post:
        // see TikTok_PrivatePostAndRestrictedPostAskForSignIn.
        var gone = new FakeHttpHandler().Add(TikTokUrl, page("{\"statusCode\":10215,\"statusMsg\":\"video_not_exist\"}"));
        Assert.Equal(MediaErrorCode.VideoUnavailable, (await Resolve(gone, TikTokUrl)).Error!.Code);

        var priv = new FakeHttpHandler().Add(TikTokUrl, page("{\"statusCode\":10222}"));
        Assert.Equal(MediaErrorCode.LoginRequired, (await Resolve(priv, TikTokUrl)).Error!.Code);
    }
    [Fact]
    public async Task TikTok_OneVerifiedMirrorPerQualityPreservesSignatureAndCodec()
    {
        const string body = """
        <script id="__UNIVERSAL_DATA_FOR_REHYDRATION__">{"__DEFAULT_SCOPE__":{"webapp.video-detail":{"statusCode":0,"itemInfo":{"itemStruct":{"id":"7234567890123456789","desc":"Fixture","video":{"duration":22,"width":576,"height":1024,"bitrateInfo":[{"GearName":"hd","CodecType":"h265_hvc1","PlayAddr":{"DataSize":"4096","Width":1080,"Height":1920,"UrlList":["https://v16.tiktokcdn.com/a?signature=a%2Bb&expire=4102444800","https://v19.tiktokcdn.com/a?signature=c%2Fd&expire=4102444800"]}}],"playAddr":{"UrlList":["https://www.tiktok.com/aweme/v1/play/?video_id=123"]}}}}}}}</script>
        """;
        const string denied = "https://v16.tiktokcdn.com/a?signature=a%2Bb&expire=4102444800";
        const string playable = "https://v19.tiktokcdn.com/a?signature=c%2Fd&expire=4102444800";
        var handler = new FakeHttpHandler().Add(TikTokUrl, body).Add(denied, "request refused from native route", status: 403)
            .AddMedia(playable, length: 4096).Add("https://www.tiktok.com/aweme/v1/play/?video_id=123", "<html>Challenge</html>");
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var format = Assert.Single(result.Item!.Representations);
        Assert.Equal("h265", format.VideoCodec);
        Assert.Equal(1920, format.Height);
        Assert.Equal(4096, format.FileSize);
        Assert.Equal(playable, format.Url.AbsoluteUri);
        // Page, ranged and ordinary GET of the refused mirror, then the verified mirror.
        // The site API address is not requested once a verified representation exists.
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(0, handler.Count("/aweme/v1/play/"));
    }

    [Theory]
    [InlineData("session=fixture; Domain=.tiktok.com; Path=/; Secure", "session=fixture")]
    [InlineData("session=fixture; Path=/; Secure", null)]
    [InlineData("session=fixture; Domain=.tiktok.com; Path=/account; Secure", null)]
    public async Task TikTok_AnonymousSessionHonorsCookieDomainAndPath(string setCookie, string? expected)
    {
        const string media = "https://v16-webapp-prime.us.tiktok.com/video/tos/fixture/?signature=fixture";
        string body = "<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">{\"__DEFAULT_SCOPE__\":{\"webapp.video-detail\":{\"statusCode\":0,\"itemInfo\":{\"itemStruct\":{\"id\":\"7234567890123456789\",\"video\":{\"playAddr\":\"" + media + "\"}}}}}}</script>";
        var h = new FakeHttpHandler().Add(TikTokUrl, body, headers: new() { ["Set-Cookie"] = setCookie }).AddMedia(media);
        var result = await Resolve(h, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(expected, Assert.Single(result.Item!.Representations).Context.CookieFor(new Uri(media)));
    }

    [Fact]
    public async Task TikTok_ExactBrowserCdnCredentialsFollowOnlyTheirDeclaredPaths()
    {
        const string first = "https://v16.tiktokcdn.com/video/current";
        const string second = "https://v19.tiktokcdn.com/video/final";
        const string other = "https://v16.tiktokcdn.com/video/unrelated";
        var handler = new FakeHttpHandler().Add(TikTokUrl,
            TikTokState("{\"duration\":9,\"playAddr\":\"" + first + "\"}"))
            .AddRedirect(first, second).AddMedia(second);
        using var resolver = T.Resolver(handler);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new Uri(TikTokUrl),
            Browser = new BrowserDiscoveryMessage
            {
                Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = TikTokUrl,
                Authorization = new BrowserAuthorization
                {
                    Origin = "https://www.tiktok.com", ConsentGranted = true, CookieHeader = "page=fixture",
                    HostCookies = new() { [first] = "first=fixture", [second] = "second=fixture" }
                }
            }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("first=fixture", Assert.Single(handler.Requests, r => r.Url.AbsoluteUri == first).Headers["Cookie"]);
        Assert.Equal("second=fixture", Assert.Single(handler.Requests, r => r.Url.AbsoluteUri == second).Headers["Cookie"]);
        var ctx = Assert.Single(result.Item!.Representations).Context;
        Assert.Equal("first=fixture", ctx.CookieFor(new Uri(first)));
        Assert.Equal("second=fixture", ctx.CookieFor(new Uri(second)));
        Assert.Null(ctx.CookieFor(new Uri(other)));
        Assert.Null(ctx.CookieFor(new Uri(TikTokUrl)));
    }

    // ---- acquisition rules reconciled against the reference extractor and observed CDN behaviour ----

    private static string TikTokState(string video) =>
        "<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">{\"__DEFAULT_SCOPE__\":{\"webapp.video-detail\":{\"statusCode\":0,\"itemInfo\":{\"itemStruct\":{\"id\":\"7234567890123456789\",\"desc\":\"Fixture\",\"author\":{\"uniqueId\":\"fixtureuser\"},\"video\":"
        + video + "}}}}}</script>";

    // A file-type box, then sample data that runs past the 16 KiB probe window, then room for a
    // trailing index: the shape of a real progressive MP4 whose index follows its samples.
    private static byte[] Mp4Shaped(int length = 40_000)
    {
        var bytes = new byte[length];
        new byte[] { 0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 2, 0,
            (byte)'i', (byte)'s', (byte)'o', (byte)'m', (byte)'m', (byte)'p', (byte)'4', (byte)'2' }.CopyTo(bytes, 0);
        new byte[] { 0, 0, 0, 8, (byte)'m', (byte)'o', (byte)'o', (byte)'v' }.CopyTo(bytes, 24);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(32), (uint)(length - 32));
        "mdat"u8.CopyTo(bytes.AsSpan(36));
        return bytes;
    }

    [Fact]
    public async Task TikTok_PlayerAddressListedAsSourceObjectsIsRead()
    {
        const string media = "https://v16-webapp-prime.tiktok.com/video/tos/fixture/play/?signature=abc";
        var handler = new FakeHttpHandler().Add(TikTokUrl, TikTokState("{\"duration\":9,\"playAddr\":[{\"src\":\"" + media + "\"}]}")).AddMedia(media);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(media, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
    }

    [Fact]
    public async Task TikTok_PersistedStateWithAlternateAddressFieldsRemainsBoundToTheRequestedPost()
    {
        const string media = "https://v16.tiktokcdn.com/video/exact?sig=a%2Bb";
        const string neighbor = "https://v16.tiktokcdn.com/video/neighbor";
        var handler = new FakeHttpHandler().Add(TikTokUrl, """
            <script id="sigi-persisted-data">{"ItemModule":{"7234567890123456789":{"id":"7234567890123456789","video":{"duration":9,"playAddr":{"url_list":[{"url":"//v16.tiktokcdn.com/video/exact?sig=a%2Bb"}]}}},"7234567890123456790":{"id":"7234567890123456790","video":{"playAddr":"https://v16.tiktokcdn.com/video/neighbor"}}}}</script>
            """).AddMedia(media).AddMedia(neighbor);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(media, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal(0, handler.Count(neighbor));
    }

    [Fact]
    public async Task TikTok_DownloadUrlIsUsedWhenTheDownloadAddressIsEmpty()
    {
        const string media = "https://v16-webapp-prime.tiktok.com/video/tos/fixture/download/?signature=abc";
        var handler = new FakeHttpHandler()
            .Add(TikTokUrl, TikTokState("{\"duration\":9,\"playAddr\":\"\",\"downloadAddr\":\"\",\"download\":{\"url\":\"" + media + "\"}}")).AddMedia(media);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var format = Assert.Single(result.Item!.Representations);
        Assert.Equal("tiktok-download", format.Id);
        Assert.Equal(media, format.Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("application/octet-stream")]
    [InlineData("binary/octet-stream")]
    [InlineData("Video/MP4")]
    public async Task TikTok_ExtensionlessCdnIsJudgedByItsBytesNotItsDeclaredType(string contentType)
    {
        const string media = "https://v16-webapp-prime.tiktok.com/video/tos/useast2a/fixture/?mime_type=video_mp4&signature=abc";
        var handler = new FakeHttpHandler().Add(TikTokUrl, TikTokState("{\"duration\":9,\"playAddr\":\"" + media + "\"}"))
            .AddBinary(media, Mp4Shaped(), contentType);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(40_000, Assert.Single(result.Item!.Representations).FileSize);
    }

    [Fact]
    public async Task TikTok_NonMediaAnswerIsNamedAndNeverAccepted()
    {
        const string media = "https://v16-webapp-prime.tiktok.com/video/tos/fixture/?signature=abc";
        var handler = new FakeHttpHandler().Add(TikTokUrl, TikTokState("{\"duration\":9,\"playAddr\":\"" + media + "\"}"))
            .Add(media, "<html>Verify to continue</html>", "application/octet-stream");
        var result = await Resolve(handler, TikTokUrl);
        Assert.False(result.IsSuccess);
        Assert.Equal(MediaErrorCode.NoDownloadableMedia, result.Error!.Code);
        Assert.Contains("no MP4 signature", result.Error.Diagnostic);
    }

    private sealed class PlaybackObserver(Action<DiscoveryProgress> report) : IProgress<DiscoveryProgress>
    {
        public void Report(DiscoveryProgress value) => report(value);
    }

    [Fact]
    public async Task TikTok_PlaybackFirstMovesVerifiedProgressAheadOfSlowAlternativesWithoutDroppingFormats()
    {
        const string play = "https://v16.tiktokcdn.com/fixture-play.mp4";
        string[] alternatives = Enumerable.Range(0, 3).Select(i => $"https://v16.tiktokcdn.com/quality-{i}.mp4").ToArray();
        string qualities = string.Join(",", alternatives.Select((url, i) =>
            $"{{\"GearName\":\"q{i}\",\"CodecType\":\"h264\",\"PlayAddr\":{{\"Width\":{640 + 160 * i},\"Height\":{360 + 90 * i},\"UrlList\":[\"{url}\"]}}}}"));
        string page = TikTokState("{\"duration\":9,\"playAddr\":\"" + play + "\",\"bitrateInfo\":[" + qualities + "]}");
        async Task<(MediaDiscoveryResult Result, int FirstRequestCount, double FirstMs, int Total)> Run(bool early)
        {
            var h = new FakeHttpHandler { DelayFor = url => url.AbsolutePath.Contains("quality-") ? TimeSpan.FromMilliseconds(180) : TimeSpan.Zero };
            h.Add(TikTokUrl, page).AddMedia(play);
            foreach (string url in alternatives) h.AddMedia(url);
            using var resolver = T.Resolver(h);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int firstCount = -1;
            double firstMs = -1;
            var res = await resolver.ResolveAsync(new MediaDiscoveryRequest
            {
                Url = new(TikTokUrl), Options = new DiscoveryOptions { PreferPlaybackFirst = early },
                Progress = new PlaybackObserver(p =>
                {
                    if (p.RepresentationCount > 0 && firstCount < 0)
                    {
                        firstCount = h.Requests.Count;
                        firstMs = clock.Elapsed.TotalMilliseconds;
                    }
                })
            }, CancellationToken.None);
            Assert.True(res.IsSuccess, res.Error?.Diagnostic);
            Assert.Equal(early ? play : alternatives[0], h.Requests.First(r => r.Url.Host.EndsWith("tiktokcdn.com")).Url.AbsoluteUri);
            Assert.Equal(1, h.Count(play));
            return (res, firstCount, firstMs, h.Requests.Count);
        }
        var baseline = await Run(false);
        var candidate = await Run(true);
        Assert.Equal(baseline.Result.Item!.Representations.Select(r => r.Url.AbsoluteUri).Order(),
            candidate.Result.Item!.Representations.Select(r => r.Url.AbsoluteUri).Order());
        Assert.Equal(baseline.Total, candidate.Total);
        Assert.Equal(2, baseline.FirstRequestCount);
        Assert.Equal(2, candidate.FirstRequestCount);
        output.WriteLine($"First representation: baseline {baseline.FirstMs:F2} ms, candidate {candidate.FirstMs:F2} ms; {candidate.Total} requests each.");
    }

    [Fact]
    public async Task TikTok_EarlyPlaybackTimeoutLeavesOtherQualitiesAndAllowsBoundedRetry()
    {
        const string play = "https://v16.tiktokcdn.com/slow.mp4";
        const string alternate = "https://v16.tiktokcdn.com/other.mp4";
        string page = TikTokState("{\"duration\":9,\"playAddr\":\"" + play +
            "\",\"bitrateInfo\":[{\"PlayAddr\":{\"UrlList\":[\"" + alternate + "\"]}}]}");
        var h = new FakeHttpHandler().Add(TikTokUrl, page).AddMedia(play).AddMedia(alternate);
        h.DelayFor = uri => uri.AbsoluteUri == play && h.Count(play) == 1
            ? TimeSpan.FromSeconds(5) : TimeSpan.Zero;
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new(TikTokUrl), Options = new DiscoveryOptions { PreferPlaybackFirst = true }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(new[] { play, alternate }.Order(), result.Item!.Representations.Select(r => r.Url.AbsoluteUri).Order());
        Assert.Equal(2, h.Count(play));
        Assert.Equal(1, h.Count(alternate));
        Assert.Equal(4, h.Requests.Count);
    }

    [Fact]
    public async Task TikTok_PlaybackFirstKeepsMatchingQualityMetadataAndAvoidsDuplicateProbe()
    {
        const string play = "https://v16.tiktokcdn.com/matched.mp4";
        string page = TikTokState("{\"duration\":9,\"playAddr\":\"" + play +
            "\",\"bitrateInfo\":[{\"GearName\":\"hd\",\"CodecType\":\"h265_hvc1\",\"PlayAddr\":{\"Width\":1080,\"Height\":1920,\"UrlList\":[\"" + play + "\"]}}]}");
        var h = new FakeHttpHandler().Add(TikTokUrl, page).AddMedia(play);
        using var resolver = T.Resolver(h);
        var result = await resolver.ResolveAsync(new MediaDiscoveryRequest
        {
            Url = new(TikTokUrl), Options = new DiscoveryOptions { PreferPlaybackFirst = true }
        }, CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var rep = Assert.Single(result.Item!.Representations);
        Assert.Equal("h265", rep.VideoCodec);
        Assert.Equal(1920, rep.Height);
        Assert.Equal(1, h.Count(play));
    }

    [Fact]
    public async Task TikTok_FailingAlternateQualitiesCannotStarveThePlayerAddress()
    {
        const string play = "https://v16-webapp-prime.tiktok.com/video/tos/fixture/play/?signature=play";
        static string Mirror(int quality, int mirror) => "https://v" + (16 + mirror) + ".tiktokcdn.com/q" + quality + "?signature=s" + quality + mirror;
        static string Quality(int quality) => "{\"GearName\":\"gear" + quality + "\",\"CodecType\":\"h264\",\"PlayAddr\":{\"UrlList\":["
            + string.Join(",", Enumerable.Range(0, 3).Select(mirror => "\"" + Mirror(quality, mirror) + "\"")) + "]}}";
        var handler = new FakeHttpHandler()
            .Add(TikTokUrl, TikTokState("{\"duration\":9,\"bitrateInfo\":[" + Quality(0) + "," + Quality(1) + "," + Quality(2) + "],\"playAddr\":\"" + play + "\"}"))
            .AddMedia(play);
        for (int quality = 0; quality < 3; quality++)
            for (int mirror = 0; mirror < 3; mirror++)
                handler.Add(Mirror(quality, mirror), "refused", status: 403);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(play, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
    }

    [Fact]
    public async Task TikTok_AnUnprobedQualityMirrorDoesNotConsumeTheReservedPlayerAddress()
    {
        const string play = "https://v16.tiktokcdn.com/player?signature=play";
        const string download = "https://v16.tiktokcdn.com/download?signature=download";
        var handler = new FakeHttpHandler();
        string[] failed = Enumerable.Range(0, 6).Select(i => $"https://v16.tiktokcdn.com/refused{i}").ToArray();
        foreach (string url in failed) handler.Add(url, "refused", status: 403);
        static string Quality(IEnumerable<string> urls) => "{\"PlayAddr\":{\"UrlList\":["
            + string.Join(",", urls.Select(url => "\"" + url + "\"")) + "]}}";
        handler.Add(TikTokUrl, TikTokState("{\"duration\":9,\"bitrateInfo\":["
            + Quality(failed.Take(4)) + "," + Quality(failed.Skip(4).Append(play))
            + "],\"playAddr\":\"" + play + "\",\"download\":{\"url\":\"" + download + "\"}}"))
            .AddMedia(play).AddMedia(download);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(1, handler.Count("/player"));
        Assert.Equal(1, handler.Count("/download"));
    }

    [Fact]
    public async Task TikTok_ProprietaryCodecQualityIsNeitherProbedNorOffered()
    {
        const string vvc = "https://v16.tiktokcdn.com/vvc?signature=a";
        const string avc = "https://v16.tiktokcdn.com/avc?signature=b";
        string body = TikTokState("{\"duration\":9,\"bitrateInfo\":["
            + "{\"GearName\":\"adapt_1080\",\"CodecType\":\"h266\",\"PlayAddr\":{\"UrlKey\":\"v12044gd0000fixture_bytevc2_1080p_2500000\",\"UrlList\":[\"" + vvc + "\"]}},"
            + "{\"GearName\":\"normal_720\",\"CodecType\":\"h264\",\"PlayAddr\":{\"UrlKey\":\"v12044gd0000fixture_h264_720p_1200000\",\"UrlList\":[\"" + avc + "\"]}}]}");
        var handler = new FakeHttpHandler().Add(TikTokUrl, body).AddMedia(vvc).AddMedia(avc);
        var result = await Resolve(handler, TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(avc, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal(0, handler.Count("/vvc"));
    }

    [Fact]
    public async Task TikTok_PrivatePostAndRestrictedPostAskForSignIn()
    {
        static string State(string detail) => "<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">{\"__DEFAULT_SCOPE__\":{\"webapp.video-detail\":" + detail + "}}</script>";
        var privatePost = new FakeHttpHandler().Add(TikTokUrl, State("{\"statusCode\":10216,\"statusMsg\":\"status_self_see\"}"));
        Assert.Equal(MediaErrorCode.LoginRequired, (await Resolve(privatePost, TikTokUrl)).Error!.Code);
        var restricted = new FakeHttpHandler().Add(TikTokUrl,
            State("{\"statusCode\":0,\"itemInfo\":{\"itemStruct\":{\"id\":\"7234567890123456789\",\"desc\":\"Restricted\",\"isContentClassified\":true}}}"));
        Assert.Equal(MediaErrorCode.LoginRequired, (await Resolve(restricted, TikTokUrl)).Error!.Code);
    }

    [Fact]
    public async Task TikTok_NextDataPlayerLayoutIsParsed()
    {
        const string body = """
        <script id="__NEXT_DATA__" type="application/json">{"props":{"pageProps":{"statusCode":0,"itemInfo":{"itemStruct":{"id":"7234567890123456789","desc":"Next layout","video":{"duration":9,"playAddr":"https://v16.tiktokcdn.com/video.mp4?signature=abc"}}}}}}</script>
        """;
        var result = await Resolve(new FakeHttpHandler().Add(TikTokUrl, body)
            .AddMedia("https://v16.tiktokcdn.com/video.mp4?signature=abc"), TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("Next layout", result.Item!.Title);
        Assert.Equal(TimeSpan.FromSeconds(9), result.Item.Duration);
        Assert.Equal("https://v16.tiktokcdn.com/video.mp4?signature=abc", Assert.Single(result.Item.Representations).Url.AbsoluteUri);
    }

    [Fact]
    public async Task TikTok_AmbiguousFirstLayoutDoesNotHideExactSecondLayout()
    {
        const string body = """
        <script id="__UNIVERSAL_DATA_FOR_REHYDRATION__">{"__DEFAULT_SCOPE__":{"webapp.video-detail":{"statusCode":10204,"statusMsg":"unavailable"}}}</script>
        <script id="__NEXT_DATA__">{"props":{"pageProps":{"statusCode":0,"itemInfo":{"itemStruct":{"id":"7234567890123456789","desc":"Exact video","video":{"duration":9,"playAddr":"https://v16.tiktokcdn.com/video.mp4?signature=abc"}}}}}}</script>
        """;
        var result = await Resolve(new FakeHttpHandler().Add(TikTokUrl, body)
            .AddMedia("https://v16.tiktokcdn.com/video.mp4?signature=abc"), TikTokUrl);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal("Exact video", result.Item!.Title);
    }

    [Fact]
    public async Task TikTok_ExplicitRegionRefusalRemainsTerminal()
    {
        const string body = """
        <script id="__UNIVERSAL_DATA_FOR_REHYDRATION__">{"__DEFAULT_SCOPE__":{"webapp.video-detail":{"statusCode":10204,"statusMsg":"Not available in your region"}}}</script>
        """;
        var result = await Resolve(new FakeHttpHandler().Add(TikTokUrl, body), TikTokUrl);
        Assert.Equal(MediaErrorCode.RegionRestricted, result.Error!.Code);
        Assert.False(result.Error.BrowserMayHelp);
    }

    [Theory]
    [InlineData(10204, MediaErrorCode.BrowserContextRequired)]
    [InlineData(10222, MediaErrorCode.LoginRequired)]
    [InlineData(10223, MediaErrorCode.LoginRequired)]
    public async Task TikTok_StatusCodesAreTyped(int status, MediaErrorCode expected)
    {
        string body = "<script id=\"__UNIVERSAL_DATA_FOR_REHYDRATION__\">{\"__DEFAULT_SCOPE__\":{\"webapp.video-detail\":{\"statusCode\":" + status + ",\"statusMsg\":\"fixture\"}}}</script>";
        var result = await Resolve(new FakeHttpHandler().Add(TikTokUrl, body), TikTokUrl);
        Assert.Equal(expected, result.Error!.Code);
    }

}
