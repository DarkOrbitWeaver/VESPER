using System.Diagnostics;
using Vesper.MediaResolver.Core;
using Vesper.MediaResolver.Discovery;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols;
using Vesper.MediaResolver.Tests.TestSupport;
using Xunit;
using Xunit.Abstractions;

namespace Vesper.MediaResolver.Tests.DiscoveryTests;

public sealed class CandidateSchedulingTests(ITestOutputHelper output)
{
    private const string Audio = "https://cdn.example.test/song.mp3";
    private const string Declared = "https://cdn.example.test/declared.m3u8";
    private const string Hidden = "https://cdn.example.test/hidden";
    private const string Later = "https://cdn.example.test/later.m3u8";
    private const string HlsMime = "application/vnd.apple.mpegurl";
    private const string Playlist = "#EXTM3U\n#EXT-X-TARGETDURATION:5\n#EXTINF:5,\nsegment.ts\n#EXT-X-ENDLIST\n";

    private sealed class ConcurrentHandler(FakeHttpHandler fixture) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _inner = new(fixture);
        private int _active, _peak;
        public int Peak => Volatile.Read(ref _peak);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            int active = Interlocked.Increment(ref _active);
            int peak;
            while (active > (peak = Volatile.Read(ref _peak)))
                if (Interlocked.CompareExchange(ref _peak, active, peak) == peak) break;
            try { return await _inner.SendAsync(request, ct); }
            finally { Interlocked.Decrement(ref _active); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static async Task<(CandidateOutcome Outcome, int Peak, int Requests, double Ms, string[] Urls)> Run(
        bool overlap, int quota, MediaCandidate[] candidates)
    {
        var fixture = new FakeHttpHandler { Delay = TimeSpan.FromMilliseconds(180) };
        fixture.AddMedia(Audio, "audio/mpeg", 4096)
            .Add(Declared, Playlist, HlsMime).Add(Hidden, Playlist, HlsMime).Add(Later, Playlist, HlsMime);
        var handler = new ConcurrentHandler(fixture);
        var options = new ResolverOptions { AllowPrivateNetworks = true, MaxConcurrentRequests = 2,
            MaxManifestsPerPage = quota, OverlapDeclaredManifests = overlap };
        using var http = new SecureHttpClient(options, handler);
        var processor = new CandidateProcessor(http, new ManifestResolver(http, options), options);
        var clock = Stopwatch.StartNew();
        var result = await processor.ProcessAsync(candidates, MediaRequestContext.Empty, CancellationToken.None);
        return (result, handler.Peak, fixture.Requests.Count, clock.Elapsed.TotalMilliseconds,
            fixture.Requests.Select(r => r.Url.AbsoluteUri).ToArray());
    }

    [Fact]
    public async Task DeclaredManifestOverlapsDirectProbeWithinOneNetworkBudget()
    {
        MediaCandidate[] candidates = [new(new Uri(Audio), CandidateKind.Direct, "audio/mpeg"),
            new(new Uri(Declared), CandidateKind.Hls)];
        var baseline = await Run(false, 2, candidates);
        var candidate = await Run(true, 2, candidates);
        Assert.Equal(2, baseline.Outcome.Representations.Count);
        Assert.Equal(baseline.Outcome.Representations.Select(r => (r.Id, r.Url, r.Protocol)),
            candidate.Outcome.Representations.Select(r => (r.Id, r.Url, r.Protocol)));
        Assert.Equal(baseline.Requests, candidate.Requests);
        Assert.Equal(1, baseline.Peak);
        Assert.Equal(2, candidate.Peak);
        output.WriteLine($"Complete result: baseline {baseline.Ms:F2}ms, overlap {candidate.Ms:F2}ms, requests {candidate.Requests}.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EarlierAmbiguousManifestRetainsItsQuotaAndOrdinal(int quota)
    {
        MediaCandidate[] candidates = [new(new Uri(Hidden), CandidateKind.Unknown),
            new(new Uri(Declared), CandidateKind.Hls), new(new Uri(Later), CandidateKind.Hls)];
        var baseline = await Run(false, quota, candidates);
        var candidate = await Run(true, quota, candidates);
        Assert.Equal(quota, baseline.Outcome.Representations.Count);
        Assert.Equal(baseline.Outcome.Representations.Select(r => (r.Id, r.Url, r.Protocol)),
            candidate.Outcome.Representations.Select(r => (r.Id, r.Url, r.Protocol)));
        Assert.Equal(baseline.Requests, candidate.Requests);
        Assert.DoesNotContain(Later, candidate.Urls);
        if (quota == 1) Assert.DoesNotContain(Declared, candidate.Urls);
        else Assert.StartsWith("m1-", candidate.Outcome.Representations[1].Id);
    }
}
