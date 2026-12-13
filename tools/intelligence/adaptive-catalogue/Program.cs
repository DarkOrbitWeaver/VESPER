// Research-only cross-check: production HLS/DASH parsers and catalogue
// verification against the exact URL digests emitted by offline Chromium.
// No native host, network fetch, media transfer or acquisition authorization.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Protocols.Hls;
using Vesper.MediaResolver.Protocols.Dash;

if (args.Length != 2) throw new ArgumentException("Specify browser receipt and a new output path.");
if (new FileInfo(args[0]).Length > 2 * 1024 * 1024 || File.Exists(args[1]))
    throw new InvalidOperationException("Invalid receipt size or output already exists.");
byte[] receipt = File.ReadAllBytes(args[0]);
using var doc = JsonDocument.Parse(receipt);
var root = doc.RootElement;
if (root.GetProperty("schema").GetString() != "vesper.controlled-adaptive-witness/1" ||
    root.GetProperty("status").GetString() != "passed" ||
    root.GetProperty("origin").GetString() != "https://adaptive.example.test")
    throw new InvalidOperationException("Expected passed controlled browser receipt.");
const string origin = "https://adaptive.example.test";
string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin + s))).ToLowerInvariant();
if (root.TryGetProperty("rangeManifest", out var rangeManifest))
{
    var rangeUrl = new Uri(origin + "/r/index.m3u8");
    var catalogue = HlsRepresentationBuilder.FromMedia(HlsParser.Parse(rangeManifest.GetString()!, rangeUrl).Media!, rangeUrl, MediaRequestContext.Empty).Representations;
    var rangeCase = root.GetProperty("cases").EnumerateArray().Single(r => r.GetProperty("name").GetString() == "three exact ranges of the same resource remain distinct");
    var observed = rangeCase.GetProperty("evidence").GetProperty("paths").EnumerateArray()
        .Select(p => p.GetProperty("rangeFingerprint").GetString()).Where(p => p != null).Select(p => p!).Distinct().ToArray();
    var expected = rangeCase.GetProperty("expected").EnumerateArray().Select(p => p.GetString()!).ToArray();
    var initial = root.GetProperty("extents")[0];
    string RangeHash(string url, long offset, long length) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"vesper-range-v1\n{url}\n{offset}\n{length}")))).ToLowerInvariant();
    string initDigest = RangeHash(origin + "/r/whole.mp4", initial.GetProperty("offset").GetInt64(), initial.GetProperty("length").GetInt64());
    var checks = new[] {
        new { name = "complete exact-range catalogue", pass = ManifestPlaybackEvidence.IsWholeSegmentCatalogue(catalogue) },
        new { name = "browser range fingerprints cross native parser", pass = observed.Length == 3 && observed.Order().SequenceEqual(expected.Order()) && ManifestPlaybackEvidence.MatchingWitnesses(catalogue, observed).Order().SequenceEqual(expected.Order()) },
        new { name = "initialization, unqualified URL and unrelated extent do not match", pass = ManifestPlaybackEvidence.MatchingWitnesses(catalogue, [initDigest, Hash("/r/whole.mp4"), RangeHash(origin + "/r/whole.mp4", 1, 1)]).Count == 0 }
    };
    bool rangePassed = checks.All(c => c.pass);
    var rangeResult = new { schema = "vesper.controlled-native-range/1", status = rangePassed ? "passed" : "failed", cases = checks };
    using (var file = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write))
    using (var writer = new StreamWriter(file)) writer.WriteLine(JsonSerializer.Serialize(rangeResult, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine(JsonSerializer.Serialize(rangeResult));
    return rangePassed ? 0 : 1;
}
var manifests = root.GetProperty("manifests");
var hlsUrl = new Uri(origin + "/a/index.m3u8");
var dashUrl = new Uri(origin + "/b/index.mpd");
var hls = HlsRepresentationBuilder.FromMedia(HlsParser.Parse(manifests.GetProperty("hls").GetString()!, hlsUrl).Media!, hlsUrl, MediaRequestContext.Empty).Representations;
var dash = DashRepresentationBuilder.Build(DashParser.Parse(manifests.GetProperty("dash").GetString()!, dashUrl), dashUrl, MediaRequestContext.Empty).Representations;
var rows = root.GetProperty("cases").EnumerateArray().ToArray();
JsonElement Find(string name) => rows.Single(r => r.GetProperty("name").GetString() == name && r.GetProperty("pass").GetBoolean());
string[] Fingerprints(JsonElement evidence) => evidence.GetProperty("paths").EnumerateArray()
    .Select(p => p.GetProperty("fingerprint").GetString()).Where(s => s is not null).Select(s => s!).Distinct().ToArray();
var results = new List<object>();
bool all = true;
void Check(string name, string[] input, string[] expectedHls, string[] expectedDash)
{
    var h = ManifestPlaybackEvidence.MatchingWitnesses(hls, input);
    var d = ManifestPlaybackEvidence.MatchingWitnesses(dash, input);
    bool pass = h.Order().SequenceEqual(expectedHls.Order()) && d.Order().SequenceEqual(expectedDash.Order());
    all &= pass;
    results.Add(new { name, pass, hls = h, dash = d, inputCount = input.Length });
}
string init = Hash("/shared/init.mp4"), shared = Hash("/shared/seg-1.m4s");
string a2 = Hash("/a/seg-2.m4s"), a3 = Hash("/a/seg-3.m4s");
string b2 = Hash("/b/seg-2.m4s"), b3 = Hash("/b/seg-3.m4s");
var sharedCase = Find("shared media segment is witnessed by both players");
var full = Find("same bytes at different URLs retain distinct delivery witnesses");
var recycled = Find("recycled element drops prior generation media witnesses");
Check("shared init is never media membership", [init], [], []);
Check("browser shared segment, player A", Fingerprints(sharedCase.GetProperty("a")), [shared], [shared]);
Check("browser shared segment, player B", Fingerprints(sharedCase.GetProperty("b")), [shared], [shared]);
Check("browser full player A", Fingerprints(full.GetProperty("a")), [shared, a2, a3], [shared]);
Check("browser full player B", Fingerprints(full.GetProperty("b")), [shared], [shared, b2, b3]);
Check("recycled player A", Fingerprints(recycled.GetProperty("recycled")), [shared], [shared, b2]);
Check("unaffected player B", Fingerprints(recycled.GetProperty("stillB")), [shared], [shared, b2, b3]);
Check("duplicate input and unrelated URL", [shared, shared, Hash("/not-in-manifest.m4s")], [shared], [shared]);
Check("witness budget overflow", Enumerable.Repeat(shared, 25).ToArray(), [], []);
bool completeHls = ManifestPlaybackEvidence.IsWholeSegmentCatalogue(hls);
bool completeDash = ManifestPlaybackEvidence.IsWholeSegmentCatalogue(dash);
all &= completeHls && completeDash;
results.Add(new { name = "complete single-representation catalogues", pass = completeHls && completeDash, completeHls, completeDash });
var result = new { schema = "vesper.controlled-native-catalogue/1", status = all ? "passed" : "failed",
    sourceReceiptSha256 = Convert.ToHexString(SHA256.HashData(receipt)).ToLowerInvariant(),
    passed = all, cases = results };
string json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
using (var output = new FileStream(args[1], FileMode.CreateNew, FileAccess.Write))
using (var writer = new StreamWriter(output)) writer.WriteLine(json);
Console.WriteLine(JsonSerializer.Serialize(new { result.status, count = results.Count, passed = all, completeHls, completeDash }));
return all ? 0 : 1;