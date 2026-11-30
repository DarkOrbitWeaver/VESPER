using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Extractors;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

public class ResolverCoreTests
{
    private sealed class FixedAdapter(MediaDiscoveryResult answer) : IMediaSourceAdapter
    {
        public bool CanHandle(Uri url) => true;
        public Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request, CancellationToken cancellationToken) => Task.FromResult(answer);
    }

    private static AdapterDescriptor Fixed(MediaDiscoveryResult answer) => new("fixture", "Fixture", _ => true,
        _ => new FixedAdapter(answer), new(["media.generic-fixture.example"], ["*"], true, false, false, false, "none", [], ""));

    private sealed class BrokenAdapter(ResolverServices services, Exception failure) : IMediaSourceAdapter
    {
        public bool CanHandle(Uri url) => true;
        public async Task<MediaDiscoveryResult> ResolveAsync(MediaDiscoveryRequest request, CancellationToken ct)
        {
            request.PageResponse = (await services.Http.GetStringAsync(request.Url, MediaRequestContext.Empty, ct)).EnsureSuccess();
            throw failure;
        }
    }

    private static AdapterDescriptor Broken(Exception failure) => new("broken", "Broken fixture", _ => true,
        svc => new BrokenAdapter(svc, failure), new(["fixture.example"], ["*"], true, false, false, false, "none", [], ""));

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task StructuralParserExceptionReusesOnlyAnExactProgram(bool diagnostics, bool matching)
    {
        const string page = "https://fixture.example/video/123456";
        const string media = "https://cdn.example/video.mp4";
        string id = matching ? "123456" : "999999";
        string html = "<script type=\"application/json\">{\"id\":\"" + id
            + "\",\"video\":{\"sources\":[{\"src\":\"" + media + "\",\"type\":\"video/mp4\"}]}}</script>";
        var h = new FakeHttpHandler().Add(page, html).AddMedia(media, "video/mp4", 4096);
        using var resolver = new DefaultMediaResolver(new ResolverOptions { CacheTtl = TimeSpan.Zero,
            DevelopmentDecision = diagnostics ? _ => { } : null }, h, [Broken(new System.Text.Json.JsonException())]);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.Equal(matching, result.IsSuccess);
        Assert.Equal(1, h.Count(page));
        if (matching)
        {
            Assert.Equal("123456", result.Item!.VerifiedPostId);
            Assert.Equal(media, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        }
        else
        {
            Assert.Equal(MediaErrorCode.SourceChanged, result.Error!.Code);
            Assert.Equal(0, h.Count(media));
        }
    }

    [Theory]
    [InlineData(404, true)]
    [InlineData(200, true)]
    [InlineData(403, false)]
    [InlineData(429, false)]
    public async Task ExactProgramRecoveryTriesNewFieldsAfterDeadKnownAddress(int status, bool recover)
    {
        const string page = "https://fixture.example/video/123456";
        const string dead = "https://cdn.example/old.mp4";
        const string current = "https://cdn.example/current.mp4";
        const string other = "https://cdn.example/neighbor.mp4";
        string html = "<script type=\"application/json\">"
            + """{"items":[{"id":"123456","video_url":"https://cdn.example/old.mp4","width":720,"browser_native_hd_url":"https://cdn.example/current.mp4"},{"id":"999999","video_url":"https://cdn.example/neighbor.mp4"}]}"""
            + "</script>";
        var h = new FakeHttpHandler().Add(page, html).Add(dead, "not media", "text/html", status: status)
            .AddMedia(current).AddMedia(other);
        using var resolver = new DefaultMediaResolver(T.Options(), h, [Broken(new System.Text.Json.JsonException())]);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.Equal(recover, result.IsSuccess);
        Assert.Equal(0, h.Count(other));
        Assert.Equal(1, h.Count(page));
        if (recover)
        {
            Assert.Equal("123456", result.Item!.VerifiedPostId);
            Assert.Equal(current, Assert.Single(result.Item.Representations).Url.AbsoluteUri);
        }
        else Assert.Equal(0, h.Count(current));
    }

    [Fact]
    public async Task ParserRouteDoesNotConvertARateLimitIntoRecovery()
    {
        const string page = "https://fixture.example/video/123456";
        const string media = "https://cdn.example/video.mp4";
        string html = "<script type=\"application/json\">{\"id\":\"123456\",\"video_url\":\"" + media + "\"}</script>";
        var h = new FakeHttpHandler().Add(page, html).AddMedia(media, "video/mp4", 4096);
        using var resolver = new DefaultMediaResolver(T.Options(), h, [Broken(new MediaResolverException(MediaErrors.RateLimited("fixture")))]);
        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);
        Assert.Equal(MediaErrorCode.RateLimited, result.Error!.Code);
        Assert.Equal(0, h.Count(media));
        Assert.Equal(1, h.Count(page));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnusableSpecialistAnswer_DoesNotHideGenericVerifiedFile(bool expired)
    {
        const string url = "https://media.generic-fixture.example/a.mp4";
        var h = new FakeHttpHandler().AddMedia(url, "video/mp4");
        var item = expired ? T.Item(T.Video("expired", 720) with { ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1) }) : T.Item();
        var observations = new List<DiscoveryDecision>();
        using var resolver = new DefaultMediaResolver(new ResolverOptions { CacheTtl = TimeSpan.Zero,
            DevelopmentDecision = observations.Add }, h, [Fixed(MediaDiscoveryResult.FromItem(item))]);
        var result = await resolver.ResolveAsync(T.Req(url), CancellationToken.None);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Contains(result.Item!.Representations, rep => rep.Url.AbsoluteUri == url);
        Assert.NotEmpty(h.Requests);
        Assert.Contains(observations, step => step.Phase == "route-finalized" && step.Route == "fixture" && step.After == 0);
        Assert.Contains(observations, step => step.Phase == "route-finalized" && step.Route == "generic-fallback" && step.After > 0);
        Assert.Contains(observations, step => step.Phase == "lookup-finished" && step.NetworkRequests > 0);
    }

    [Theory]
    [InlineData(MediaErrorCode.DrmProtected)]
    [InlineData(MediaErrorCode.RateLimited)]
    [InlineData(MediaErrorCode.BlockedBySecurityPolicy)]
    [InlineData(MediaErrorCode.AuthorizationRequired)]
    public async Task TerminalSpecialistRefusal_DoesNotTriggerGenericFetch(MediaErrorCode code)
    {
        const string url = "https://media.generic-fixture.example/a.mp4";
        var h = new FakeHttpHandler().AddMedia(url, "video/mp4");
        var error = new MediaError(code, "refused", "fixture", false, true, true);
        using var resolver = new DefaultMediaResolver(T.Options(), h, [Fixed(MediaDiscoveryResult.Failure(error))]);
        var result = await resolver.ResolveAsync(T.Req(url), CancellationToken.None);
        Assert.Equal(code, result.Error!.Code);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public void Construction_DoesNoWork_AndOpensNoConnections()
    {
        var h = new FakeHttpHandler();
        using var r = new DefaultMediaResolver(new ResolverOptions(), h);
        Assert.Empty(h.Requests);
        Assert.Equal(0, r.NetworkRequestCount);
        Assert.NotEmpty(r.Adapters);
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    public async Task UnsafeRequestUrls_AreRejectedWithoutAnyRequest(string url)
    {
        var h = new FakeHttpHandler();
        using var r = T.Resolver(h);
        Uri.TryCreate(url, UriKind.Absolute, out var uri);
        var res = await r.ResolveAsync(new MediaDiscoveryRequest { Url = uri! }, CancellationToken.None);
        Assert.Equal(MediaErrorCode.BlockedBySecurityPolicy, res.Error!.Code);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Cache_ServesRepeatedLookups_ButNeverForBrowserCredentials()
    {
        var h = new FakeHttpHandler().AddMedia("https://media.generic-fixture.example/a.mp4", "video/mp4");
        using var r = new DefaultMediaResolver(new ResolverOptions { CacheTtl = TimeSpan.FromMinutes(1) }, h);
        var req = T.Req("https://media.generic-fixture.example/a.mp4");

        await r.ResolveAsync(req, CancellationToken.None);
        int after1 = h.Requests.Count;
        await r.ResolveAsync(req, CancellationToken.None);
        Assert.Equal(after1, h.Requests.Count);                          // second call came from the cache

        r.ClearCache();
        await r.ResolveAsync(req, CancellationToken.None);
        Assert.True(h.Requests.Count > after1);
    }

    [Fact]
    public async Task Cache_IsDisabledWithZeroTtl()
    {
        var h = new FakeHttpHandler().AddMedia("https://media.generic-fixture.example/a.mp4", "video/mp4");
        using var r = T.Resolver(h);
        var req = T.Req("https://media.generic-fixture.example/a.mp4");
        await r.ResolveAsync(req, CancellationToken.None);
        int after1 = h.Requests.Count;
        await r.ResolveAsync(req, CancellationToken.None);
        Assert.Equal(after1 * 2, h.Requests.Count);
    }

    [Fact]
    public async Task Failures_AreReturnedNotThrown_AndNeverContainStackTraces()
    {
        var h = new FakeHttpHandler().Add("https://www.youtube.com/watch?v=EK3tCffac5k", "<html>garbage without any player response</html>");
        using var r = T.Resolver(h);
        var res = await r.ResolveAsync(T.Req("https://www.youtube.com/watch?v=EK3tCffac5k"), CancellationToken.None);
        Assert.False(res.IsSuccess);
        Assert.NotEmpty(res.Error!.UserMessage);
        Assert.DoesNotContain("   at ", res.Error.UserMessage);
        Assert.DoesNotContain("   at ", res.Error.Diagnostic);
    }

    [Fact]
    public async Task CancelledToken_ThrowsOperationCanceled()
    {
        using var r = T.Resolver(new FakeHttpHandler());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.ResolveAsync(T.Req("https://example.com/a.mp4"), cts.Token));
    }

    [Fact]
    public async Task UsingADisposedResolver_Throws()
    {
        var r = T.Resolver(new FakeHttpHandler());
        r.Dispose();
        await Assert.ThrowsAnyAsync<ObjectDisposedException>(() => r.ResolveAsync(T.Req("https://example.com/a.mp4"), CancellationToken.None));
    }

    [Fact]
    public void ErrorFactories_AreCompleteAndSecretFree()
    {
        var url = new Uri("https://x.example.com/a?token=SECRET");
        var all = new[]
        {
            MediaErrors.UnsupportedSite(url), MediaErrors.NoMedia("d"), MediaErrors.Unavailable("d"), MediaErrors.LoginRequired("d"),
            MediaErrors.Region("d"), MediaErrors.Expired("d"), MediaErrors.Drm("d"), MediaErrors.UnsupportedManifest("d"),
            MediaErrors.RateLimited("d"), MediaErrors.Network("d"), MediaErrors.AuthRequired("d"), MediaErrors.SourceChanged("d"),
            MediaErrors.PartialPlaylist("d"), MediaErrors.BrowserContext("d"), MediaErrors.Blocked("d"), MediaErrors.TooLarge("d"),
            MediaErrors.Live("d"), MediaErrors.Invalid("d"), MediaErrors.NoFormat("d"), MediaErrors.FromHttpStatus(404, url)
        };
        Assert.All(all, e =>
        {
            Assert.False(string.IsNullOrWhiteSpace(e.UserMessage));
            Assert.False(string.IsNullOrWhiteSpace(e.Diagnostic));
            Assert.DoesNotContain("SECRET", e.Diagnostic);
        });
        Assert.True(MediaErrors.RateLimited("d").IsRetryable);
        Assert.False(MediaErrors.Drm("d").IsRetryable);
        Assert.True(MediaErrors.Drm("d").IsPermanent);
        Assert.True(MediaErrors.LoginRequired("d").BrowserMayHelp);
    }
}

public class CompatibilityTests
{
    [Fact]
    public void Registry_HasUniqueIdsAndCompleteCapabilityDeclarations()
    {
        var all = AdapterRegistry.Default;
        Assert.Equal(all.Count, all.Select(d => d.Id).Distinct().Count());
        Assert.All(all, d =>
        {
            Assert.NotEmpty(d.Capabilities.Domains);
            Assert.NotEmpty(d.Capabilities.UrlPatterns);
            Assert.False(string.IsNullOrWhiteSpace(d.Capabilities.Authentication));
            Assert.False(string.IsNullOrWhiteSpace(d.Capabilities.Notes));
        });
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=EK3tCffac5k", "youtube")]
    [InlineData("https://youtu.be/EK3tCffac5k", "youtube")]
    [InlineData("https://vimeo.com/76979871", "vimeo")]
    [InlineData("https://player.vimeo.com/video/76979871", "vimeo")]
    [InlineData("https://www.dailymotion.com/video/x8abc12", "dailymotion")]
    [InlineData("https://dai.ly/x8abc12", "dailymotion")]
    [InlineData("https://www.reddit.com/r/a/comments/abc123/t/", "reddit")]
    [InlineData("https://v.redd.it/abc123xyz", "reddit")]
    [InlineData("https://www.instagram.com/p/FixtureCode/", "instagram")]
    [InlineData("https://www.instagram.com/reel/FixtureCode/", "instagram")]
    [InlineData("https://www.instagram.com/stories/creator/12345/", "instagram")]
    [InlineData("https://archive.org/details/fixture_movie", "internet-archive")]
    [InlineData("https://artist.bandcamp.com/track/x", "bandcamp")]
    [InlineData("https://www.bilibili.com/video/BV1xx411c7mD", "bilibili")]
    [InlineData("https://b23.tv/abc", "bilibili")]
    [InlineData("https://www.tiktok.com/@u/video/123", "tiktok")]
    [InlineData("https://vm.tiktok.com/ZMabc/", "tiktok")]
    [InlineData("https://peertube.example.org/w/kkGMgK9ZtnKfYAgnEtQxbv", "peertube")]
    public void UrlRouting_PicksTheDedicatedAdapter(string url, string expected) =>
        Assert.Equal(expected, AdapterRegistry.Default.First(d => d.Matches(new Uri(url))).Id);

    [Theory]
    [InlineData("https://example.com/video.mp4")]
    [InlineData("https://example.com/index.html")]
    [InlineData("https://vimeo.com/channels/staffpicks")]
    [InlineData("https://www.tiktok.com/@someuser")]
    public void OtherUrls_GoToTheGenericAdapter(string url) =>
        Assert.DoesNotContain(AdapterRegistry.Default, d => d.Matches(new Uri(url)));

    [Fact]
    public void Report_NeverClaimsVerificationWithoutARecord()
    {
        var adapters = AdapterRegistry.Default.Append(Discovery.GenericAdapter.Descriptor).ToList();
        string md = CompatibilityReport.ToMarkdown(adapters);
        Assert.All(adapters, a => Assert.Contains(a.DisplayName, md));
        Assert.DoesNotContain("VerifiedWorking |", md);
        Assert.Contains("NotTested", md);

        string md2 = CompatibilityReport.ToMarkdown(adapters, [new CompatibilityRecord("vimeo", CompatibilityStatus.VerifiedWorking, new DateOnly(2026, 1, 2), "single item")]);
        Assert.Contains("VerifiedWorking", md2);
        Assert.Contains("2026-01-02", md2);
    }
}
