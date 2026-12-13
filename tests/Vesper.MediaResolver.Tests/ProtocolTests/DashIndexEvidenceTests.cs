using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols.Dash;
using Xunit;

namespace Vesper.MediaResolver.Tests.ProtocolTests;

public class DashIndexEvidenceTests
{
    private static readonly Uri Url = new("https://cdn.example.test/media.mp4?token=exact");
    private static byte[] Box(int version = 0)
    {
        int p = version == 0 ? 32 : 40;
        byte[] b = new byte[p + 24];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
        "sidx"u8.CopyTo(b.AsSpan(4));
        b[8] = (byte)version;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), 1000);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(p - 2), 2);
        for (int i = 0; i < 2; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p + 12*i), (uint)(100 + 50*i));
            BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(p + 12*i + 4), 1000);
        }
        return b;
    }
    private static SegmentPlan? Parse(byte[] b, long extra = 250, int cap = 4096) =>
        DashIndexEvidence.Parse(Url, new(0, 32), new(32, b.Length), b, 32 + b.Length + extra, cap);
    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Flat_index_preserves_exact_ranges_and_http_delivery(int version)
    {
        var b = Box(version);
        var plan = Assert.IsType<SegmentPlan>(Parse(b));
        long start = 32 + b.Length;
        Assert.Equal(new ByteRange(start,100), plan.Segments[0].Range);
        Assert.Equal(new ByteRange(start+100,150), plan.Segments[1].Range);
        Assert.Equal(2d, plan.TotalDurationSeconds);
        var rep = new MediaRepresentation { Id = "v", Url = Url, Protocol = StreamProtocol.Http, PlaybackIndexEvidence = plan };
        Assert.Null(rep.Segments);
        Assert.True(ManifestPlaybackEvidence.IsWholeSegmentCatalogue([rep]));
        string exact = Hash($"vesper-range-v1\n{Url.AbsoluteUri}\n{start}\n100");
        string wrong = Hash($"vesper-range-v1\n{Url.AbsoluteUri.Replace("exact","other")}\n{start}\n100");
        string init = Hash($"vesper-range-v1\n{Url.AbsoluteUri}\n0\n32");
        Assert.Equal(exact, Assert.Single(ManifestPlaybackEvidence.MatchingWitnesses([rep],[exact,wrong,init,Hash(Url.AbsoluteUri)])));
    }

    [Theory]
    [InlineData(0,0)] [InlineData(4,0)] [InlineData(8,2)] [InlineData(9,1)]
    [InlineData(18,0)] [InlineData(19,0)] [InlineData(23,1)] [InlineData(27,1)]
    [InlineData(29,1)] [InlineData(31,3)] [InlineData(32,128)] [InlineData(35,0)]
    public void Malformed_index_is_rejected(int position, byte value)
    {
        var b = Box();
        // Timescale is 0x000003e8, so clear both nonzero bytes in that case.
        if(position is 18 or 19) { b[18]=0; b[19]=0; }
        else b[position] = (byte)value;
        if(position==0) b[3]=0;
        Assert.Null(Parse(b));
    }

    [Fact]
    public void Incomplete_overrun_and_budget_are_rejected()
    {
        var b = Box();
        Assert.Null(Parse(b,249));
        Assert.Null(Parse(b,251));
        Assert.Null(Parse(b,250,1));
        Assert.Null(Parse(b[..^1]));
        Assert.Null(DashIndexEvidence.Parse(Url,new(0,31),new(32,b.Length),b,32+b.Length+250,4096));
    }

    [Theory]
    [InlineData("valid", true, 2)]
    [InlineData("no-validator", false, 1)]
    [InlineData("ignore-range", false, 2)]
    [InlineData("changed-validator", false, 2)]
    [InlineData("inexact", false, 0)]
    [InlineData("bad-index", false, 2)]
    [InlineData("multiple", false, 0)]
    [InlineData("slow", false, 1)]
    public async Task Resolver_preserves_http_recipe_and_only_retains_verified_index(string scenario, bool complete, int requests)
    {
        var box = Box();
        if (scenario == "bad-index") box[32] = 128;
        var payload = new byte[32 + box.Length + 250];
        box.CopyTo(payload,32);
        using var handler = new IndexHandler(payload, scenario);
        var options = new Vesper.MediaResolver.Core.ResolverOptions();
        using var client = new Vesper.MediaResolver.Core.SecureHttpClient(options, handler);
        var resolver = new Vesper.MediaResolver.Protocols.ManifestResolver(client, options);
        string representation = $"""
            <Representation id="v" bandwidth="1000">
              <BaseURL>{Url.AbsoluteUri}</BaseURL>
              <SegmentBase indexRangeExact="{(scenario == "inexact" ? "false" : "true")}" indexRange="32-{31+box.Length}">
                <Initialization range="0-31"/>
              </SegmentBase>
            </Representation>
            """;
        string xml = $"""
            <MPD mediaPresentationDuration="PT2S"><Period>
              <AdaptationSet mimeType="video/mp4" contentType="video">
                {representation}
                {(scenario == "multiple" ? representation.Replace("id=\"v\"", "id=\"v2\"") : "")}
              </AdaptationSet>
            </Period></MPD>
            """;
        var result = await resolver.ResolveTextAsync(xml,new Uri("https://cdn.example.test/index.mpd"),MediaRequestContext.Empty,CancellationToken.None);
        Assert.All(result.Representations, rep => {
            Assert.Equal(StreamProtocol.Http,rep.Protocol);
            Assert.Equal(Url,rep.Url);
            Assert.Null(rep.Segments);
            Assert.Equal(complete, rep.PlaybackIndexEvidence is not null);
        });
        Assert.Equal(complete,ManifestPlaybackEvidence.IsWholeSegmentCatalogue(result.Representations));
        Assert.Equal(requests,handler.Requests);
    }

    private sealed class IndexHandler(byte[] bytes, string scenario) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Requests++;
            if (scenario == "slow") await Task.Delay(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(Url,request.RequestUri);
            var response=new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage=request };
            if(request.Method==HttpMethod.Head)
            {
                response.Content=new ByteArrayContent([]);
                response.Content.Headers.ContentLength=bytes.Length;
            }
            else if(scenario=="ignore-range")
                response.Content=new ByteArrayContent(bytes);
            else
            {
                var range=Assert.Single(request.Headers.Range!.Ranges);
                int start=checked((int)range.From!.Value), end=checked((int)range.To!.Value);
                response.StatusCode=System.Net.HttpStatusCode.PartialContent;
                response.Content=new ByteArrayContent(bytes[start..(end+1)]);
                response.Content.Headers.ContentRange=new System.Net.Http.Headers.ContentRangeHeaderValue(start,end,bytes.Length);
            }
            response.Content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
            if(scenario!="no-validator") response.Headers.ETag=new System.Net.Http.Headers.EntityTagHeaderValue(
                scenario=="changed-validator"&&request.Method!=HttpMethod.Head ? "\"changed\"" : "\"stable\"");
            return response;
        }
    }
}
