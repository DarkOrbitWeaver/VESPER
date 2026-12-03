using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

public sealed class AcquisitionAuditRegressionTests
{
    [Theory]
    [InlineData("download", "attachment; filename*=UTF-8''recording.mp3")]
    [InlineData("download.php", "attachment; filename=recording.mp3")]
    [InlineData("download.php", "attachment; filename=fallback.bin; filename*=UTF-8''recording.mp3")]
    public async Task Generic_binary_media_uses_the_served_filename(string path, string disposition)
    {
        string url = "https://files.example/" + path;
        var handler = new FakeHttpHandler().Add(url, "ID3 fixture audio", "application/octet-stream",
            contentHeaders: new() { ["Content-Disposition"] = disposition });
        using var resolver = T.Resolver(handler);

        var result = await resolver.ResolveAsync(T.Req(url), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        var representation = Assert.Single(result.Item!.Representations);
        Assert.Equal("mp3", representation.Container);
        Assert.Equal(StreamContent.AudioOnly, representation.Content);
    }

    [Theory]
    [InlineData("w/abcdef", "videos/abcdef")]
    [InlineData("w/p/abcdef", "video-playlists/abcdef")]
    public async Task A_non_PeerTube_site_with_a_matching_path_can_use_generic_discovery(string pagePath, string apiPath)
    {
        string page = "https://ordinary.example/" + pagePath;
        string api = "https://ordinary.example/api/v1/" + apiPath;
        const string media = "https://ordinary.example/recording.mp3";
        var handler = new FakeHttpHandler()
            .Add(api, "{\"detail\":\"Route not found\"}", "application/json", status: 404)
            .Add(page, $"<audio src=\"{media}\" controls></audio>")
            .AddMedia(media, "audio/mpeg");
        using var resolver = T.Resolver(handler);

        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(media, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal(1, handler.Count(page));
    }

    [Fact]
    public async Task A_PeerTube_identified_not_found_error_is_preserved()
    {
        const string page = "https://ordinary.example/w/abcdef";
        var handler = new FakeHttpHandler().Add("https://ordinary.example/api/v1/videos/abcdef",
            "{\"detail\":\"Video not found\",\"docs\":\"https://docs.joinpeertube.org/api-rest-reference.html#operation/getVideo\"}",
            "application/problem+json", status: 404);
        using var resolver = T.Resolver(handler);

        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);

        Assert.Equal(MediaErrorCode.VideoUnavailable, result.Error!.Code);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task PeerTube_access_refusals_remain_terminal(int status)
    {
        const string page = "https://ordinary.example/w/abcdef";
        var handler = new FakeHttpHandler()
            .Add("https://ordinary.example/api/v1/videos/abcdef", "{\"error\":\"Access denied\"}",
                "application/json", status: status)
            .Add(page, "<audio src=\"/recording.mp3\"></audio>");
        using var resolver = T.Resolver(handler);

        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(MediaErrorCode.LoginRequired, result.Error!.Code);
        Assert.Equal(0, handler.Count(page));
    }

    [Fact]
    public async Task Reddit_rejects_a_response_explicitly_naming_another_post()
    {
        const string page = "https://www.reddit.com/r/test/comments/abc123/fixture/";
        var handler = new FakeHttpHandler()
            .Add("https://www.reddit.com/comments/abc123.json?raw_json=1&limit=1",
                Fixture.Load("reddit_post.json").Replace("\"id\": \"abc123\"", "\"id\": \"other123\""),
                "application/json")
            .AddFile("https://v.redd.it/abc123xyz/DASHPlaylist.mpd?a=1", "reddit_dash.mpd", "application/dash+xml");
        using var resolver = T.Resolver(handler);

        var result = await resolver.ResolveAsync(T.Req(page), CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(MediaErrorCode.SourceChanged, result.Error!.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task A_303_after_an_API_post_follows_with_a_bodyless_get()
    {
        const string start = "https://api.example/start";
        const string resultUrl = "https://api.example/result";
        var handler = new FakeHttpHandler().AddRedirect(start, resultUrl, status: 303)
            .Add(resultUrl, "{\"ok\":true}", "application/json");
        using var http = new Vesper.MediaResolver.Core.SecureHttpClient(T.Options(), handler);

        await http.PostJsonAsync(new Uri(start), "{\"request\":1}", null, null, CancellationToken.None);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Null(handler.Requests[1].Body);
    }
}