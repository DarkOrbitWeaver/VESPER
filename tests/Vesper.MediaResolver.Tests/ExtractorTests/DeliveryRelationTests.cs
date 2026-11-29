using System.Text.Json;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;

namespace Vesper.MediaResolver.Tests.ExtractorTests;

public class DeliveryRelationTests
{
    private const string Page = "https://delivery.example/watch/program-one";
    private const string Manifest = "https://list.example/objects/1801?token=fixture";
    private const string Direct = "https://file.example/objects/8013";
    private const string Neighbour = "https://list.example/other.m3u8";
    private const string Vod = "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nhttps://fragments.example/one.ts\n#EXT-X-ENDLIST";
    private static string Script(object state, string id = "page-data") => $"<script id=\"{id}\" type=\"application/json\">{JsonSerializer.Serialize(state)}</script>";

    [Theory]
    [InlineData("forward", true)]
    [InlineData("reverse", true)]
    [InlineData("duplicate", false)]
    [InlineData("external", false)]
    [InlineData("wrong-page", false)]
    [InlineData("large", false)]
    [InlineData("cycle", false)]
    [InlineData("two-scripts", false)]
    [InlineData("other-player", false)]
    public async Task LocalMainEntityDoesNotEnumerateOtherPrograms(string shape, bool available)
    {
        Dictionary<string, object> Node(string id, string type) => new() { ["@id"] = id, ["@type"] = type };
        var page = Node(shape == "wrong-page" ? Page + "-other" : Page, "WebPage");
        page["mainEntity"] = new Dictionary<string, string> { ["@id"] = "#feature" };
        var media = Node("#feature", "VideoObject");
        media["encoding"] = new Dictionary<string, string> { ["@id"] = shape == "external" ? Neighbour : shape == "cycle" ? "#feature" : "#render" };
        var render = Node("#render", "MediaObject"); render["contentUrl"] = Direct; render["encodingFormat"] = "video/mp4";
        var decoy = Node("#related", "VideoObject"); decoy["contentUrl"] = Neighbour;
        var nodes = new List<Dictionary<string, object>> { decoy, render, media, page };
        if (shape == "reverse") nodes.Reverse();
        if (shape == "duplicate") nodes.Add(render);
        if (shape == "large") nodes.AddRange(Enumerable.Range(0, 48).Select(i => Node("#tag" + i, "Thing")));
        string json = JsonSerializer.Serialize(new Dictionary<string, object> { ["@context"] = "https://schema.org", ["@graph"] = nodes });
        string html = $"<script type='application/ld+json'>{json}</script>";
        if (shape == "two-scripts") html += html.Replace(Direct, Neighbour, StringComparison.Ordinal);
        if (shape == "other-player") html += $"<video src='{Neighbour}'></video>";
        var http = new FakeHttpHandler().Add(Page, html)
            .AddMedia(Direct).Add(Neighbour, Vod, "application/vnd.apple.mpegurl");
        using var resolver = T.Resolver(http);
        var result = await resolver.ResolveAsync(T.Req(Page), default);
        Assert.Equal(available, result.IsSuccess);
        if (available) Assert.Equal(Direct, Assert.Single(result.Item!.Representations).Url.AbsoluteUri);
        Assert.Equal(available ? 2 : 1, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, r => r.Url.AbsoluteUri == Neighbour);
    }

    [Theory]
    [InlineData("default_cdn", "cdns")]
    [InlineData("activeEdge", "edges")]
    [InlineData("selected", "mirrors")]
    public async Task ALocalSelectorAndTypedColumnsRecoverAMixedDeliveryTable(string selector, string table)
    {
        var config = new { player = new { files = new Dictionary<string, object>
        {
            ["progressive"] = new[] { new { url = Direct, height = 360 } },
            ["application/vnd.apple.mpegurl"] = new Dictionary<string, object>
            {
                [selector] = "East-4", [table] = new Dictionary<string, object>
                { ["east-4"] = new { url = Neighbour }, ["East-4"] = new { uri = Manifest } }
            }
        } } };
        var http = new FakeHttpHandler().Add(Page, Script(config)).Add(Manifest, Vod, "application/vnd.apple.mpegurl")
            .AddMedia(Direct, "video/mp4").Add(Neighbour, Vod, "application/vnd.apple.mpegurl");
        using var resolver = T.Resolver(http);
        var result = await resolver.ResolveAsync(T.Req(Page), default);
        Assert.True(result.IsSuccess, result.Error?.Diagnostic);
        Assert.Equal(2, result.Item!.Representations.Count);
        Assert.Contains(result.Item.Representations, rep => rep.Protocol == StreamProtocol.Hls && rep.Url.AbsoluteUri == Manifest);
        Assert.Contains(result.Item.Representations, rep => rep.Protocol == StreamProtocol.Http && rep.Url.AbsoluteUri == Direct);
        Assert.Equal(3, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, req => req.Url.AbsoluteUri == Neighbour);
    }

    [Theory]
    [InlineData("{\"cdns\":{\"a\":\"/a.m3u8\"},\"default\":\"A\"}")]
    [InlineData("{\"edges\":{\"a\":\"/a.m3u8\",\"a\":\"/b.m3u8\"},\"active\":\"a\"}")]
    [InlineData("{\"cdns\":{\"a\":{\"src\":\"/a.m3u8\",\"href\":\"/b.m3u8\"}},\"default\":\"a\"}")]
    [InlineData("{\"episodes\":{\"a\":\"/a.m3u8\"},\"selected\":\"a\"}")]
    [InlineData("{\"cdns\":{\"a\":\"some-id\"},\"selected\":\"a\"}")]
    [InlineData("{\"cdns\":{\"a\":\"/a.m3u8\"},\"default\":\"a\",\"active\":\"b\"}")]
    public async Task MissingAmbiguousOrProgramSelectorsDoNotProbe(string descriptor)
    {
        var http = new FakeHttpHandler().Add(Page, "<script type=\"application/json\">{\"player\":{\"hls\":" + descriptor + "}}</script>");
        using var resolver = T.Resolver(http);
        Assert.False((await resolver.ResolveAsync(T.Req(Page), default)).IsSuccess);
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactRecoveryDoesNotSubstitutePageWideTagsOrRetryFailedBrowserHints(bool fresh)
    {
        const string id = "6234567890123456789", page = "https://www.tiktok.com/@fixture/video/" + id;
        var video = new { sources = new Dictionary<string, object> { ["application/vnd.apple.mpegurl"] = Manifest } };
        var item = new { id, video = fresh ? (object)video : new { } };
        var state = new { ItemModule = new Dictionary<string, object> { [id] = item } };
        var http = new FakeHttpHandler().Add(page, Script(state, "SIGI_STATE") + "<video src='" + Neighbour + "'></video>")
            .Add(Direct, "not a media file", "text/plain").Add(Manifest, Vod, "application/vnd.apple.mpegurl")
            .Add(Neighbour, Vod, "application/vnd.apple.mpegurl");
        var request = new MediaDiscoveryRequest { Url = new(page), Browser = new BrowserDiscoveryMessage
        { Schema = BrowserDiscoveryMessage.CurrentSchema, PageUrl = page, Title = "Wrong player", Subtitles = [new BrowserSubtitle { Url = "https://other.example/other.vtt", Format = "vtt", Language = "en" }],
            Candidates = [new BrowserMediaCandidate { Url = Direct, MimeType = "video/mp4" }] } };
        using var resolver = T.Resolver(http);
        var result = await resolver.ResolveAsync(request, default);
        Assert.Equal(fresh, result.IsSuccess);
        if (fresh) { Assert.Empty(result.Item!.Subtitles); Assert.NotEqual("Wrong player", result.Item.Title); Assert.Equal(id, result.Item.VerifiedPostId); Assert.Equal(Manifest, Assert.Single(result.Item.Representations).Url.AbsoluteUri); }
        Assert.Single(http.Requests, req => req.Url.AbsoluteUri == page);
        Assert.Single(http.Requests, req => req.Url.AbsoluteUri == Direct);
        Assert.DoesNotContain(http.Requests, req => req.Url.AbsoluteUri == Neighbour);
    }
}
