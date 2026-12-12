using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Vesper.Engine;

namespace Vesper.Tests;

internal static class Payloads
{
    /// <summary>Deterministic pseudo-random bytes: the known-good fixture every final file is compared with.</summary>
    public static byte[] Make(int size, int seed)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>Same size and same leading bytes, different tail: a "changed source" that a header check can miss.</summary>
    public static byte[] WithChangedTail(byte[] original, int tail = 100)
    {
        byte[] copy = [.. original];
        for (int i = copy.Length - tail; i < copy.Length; i++) copy[i] ^= 0x5A;
        return copy;
    }

    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
}

/// <summary>
/// A deterministic local HTTP server whose misbehaviour is selected by path. Each instance keeps its own
/// request counters, so a test controls exactly which request fails.
/// </summary>
internal sealed class FaultServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, int> _hits = new();
    private static readonly DateTimeOffset Modified = new(2024, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public byte[] V1 { get; }
    public byte[] V2 { get; }
    public string BaseUrl { get; private set; } = "";
    public int Hits(string path) => _hits.GetValueOrDefault(path);
    public ConcurrentQueue<string> RangeHeaders { get; } = new();
    public ConcurrentDictionary<string, string> HlsPlaylists { get; } = new();
    public ConcurrentDictionary<string, byte[]> HlsFiles { get; } = new();
    public ConcurrentDictionary<string, string> Redirects { get; } = new();
    public ConcurrentDictionary<string, ConcurrentQueue<ObservedHeaders>> Requests { get; } = new();
    // Optional synchronization point for deterministic concurrency tests.
    public Func<string, CancellationToken, Task>? BeforeResponse { get; set; }
    /// <summary>Additional range-capable payloads by path (merge-job tests register synthetic media here).</summary>
    public ConcurrentDictionary<string, byte[]> Extra { get; } = new();
    public ConcurrentDictionary<string, string> ExtraContentTypes { get; } = new();
    public ConcurrentDictionary<string, bool> ExtraWithoutValidator { get; } = new();
    public ConcurrentDictionary<string, (string Cookie, byte[] Data)> AuthenticatedFiles { get; } = new();

    public sealed record ObservedHeaders(string? Cookie, string? Authorization, string? Referer);

    public IReadOnlyList<ObservedHeaders> RequestsFor(string path) =>
        Requests.TryGetValue(path, out ConcurrentQueue<ObservedHeaders>? requests) ? requests.ToArray() : [];

    public FaultServer(int size = 2 * 1024 * 1024)
    {
        V1 = Payloads.Make(size, 1);
        V2 = Payloads.WithChangedTail(V1);
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Run(Handle);
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = _app.Urls.First().TrimEnd('/');
    }

    public string Url(string path) => BaseUrl + path;

    private readonly ConcurrentDictionary<string, bool> _reopened = new();
    public string ReopenExpired(string path, string? alias = null)
    {
        _reopened[path] = true;
        if (alias is null) return Url(path);
        Redirects[alias] = Url(path);
        return Url(alias);
    }

    private async Task Handle(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "/";
        int hit = _hits.AddOrUpdate(path, 1, (_, n) => n + 1);
        Requests.GetOrAdd(path, _ => new()).Enqueue(new ObservedHeaders(
            ctx.Request.Headers["Cookie"].FirstOrDefault(),
            ctx.Request.Headers["Authorization"].FirstOrDefault(),
            ctx.Request.Headers["Referer"].FirstOrDefault()));
        if (ctx.Request.Headers.TryGetValue("Range", out var range)) RangeHeaders.Enqueue(path + " " + range);
        if (BeforeResponse is { } before) await before(path, ctx.RequestAborted);
        HttpResponse res = ctx.Response;
        if (Redirects.TryGetValue(path, out string? location))
        {
            res.StatusCode = 302;
            res.Headers.Location = location;
            return;
        }
        if (path.StartsWith("/hls/")) { await HandleHls(ctx, path); return; }
        if (AuthenticatedFiles.TryGetValue(path, out var authenticated))
        {
            if (!string.Equals(ctx.Request.Headers.Cookie, authenticated.Cookie, StringComparison.Ordinal))
            {
                res.StatusCode = 401;
                return;
            }
            await Serve(ctx, authenticated.Data, "\"x\"", Modified);
            return;
        }
        if (Extra.TryGetValue(path, out byte[]? extra))
        {
            bool unvalidated = ExtraWithoutValidator.GetValueOrDefault(path);
            await Serve(ctx, extra, unvalidated ? null : "\"x\"", unvalidated ? null : Modified, contentType: ExtraContentTypes.GetValueOrDefault(path));
            return;
        }

        switch (path)
        {
            case "/file": await Serve(ctx, V1, "\"p1\"", Modified); break;
            case "/bounded-change":
                await Serve(ctx, hit == 1 ? V1 : V2, hit == 1 ? "\"p1\"" : "\"p2\"", Modified);
                break;
            case "/bounded-ignore-later":
                await Serve(ctx, V1, "\"p1\"", Modified, ranges: hit == 1);
                break;
            case "/bounded-short-first":
                await Serve(ctx, V1, "\"p1\"", Modified, truncate: hit == 1 ? 0.6 : null);
                break;
            case "/browser-named":
                res.Headers.ContentDisposition = "attachment; filename=\"fallback.pdf\"; filename*=UTF-8''native%20report.pdf";
                await Serve(ctx, V1, "\"p1\"", Modified, contentType: "application/pdf");
                break;
            case "/signed.iso":
                if (ctx.Request.QueryString.Value != "?t=test-ticket&P1=1796392514&P2=602&P3=2&P4=opaque%2f%2b%3d")
                    res.StatusCode = 403;
                else await Serve(ctx, V1, "\"p1\"", Modified);
                break;
            case "/media/video-only.mp4": await Serve(ctx, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", "video-only.mp4")), "\"video\"", Modified); break;
            case "/v2": await Serve(ctx, V2, "\"p2\"", Modified); break;
            case "/noetag": await Serve(ctx, V1, null, null); break;
            case "/lmonly": await Serve(ctx, V1, null, Modified); break;
            case "/norange": await Serve(ctx, V1, "\"p1\"", Modified, ranges: false); break;
            case "/range-forbidden":
                if (ctx.Request.Headers.ContainsKey("Range")) res.StatusCode = 403;
                else await Serve(ctx, V1, "\"p1\"", Modified, ranges: false);
                break;
            case "/range-bad-request":
                if (ctx.Request.Headers.ContainsKey("Range")) res.StatusCode = 400;
                else await Serve(ctx, V1, "\"p1\"", Modified, ranges: false);
                break;
            case "/media/range-bad-request.mp4":
                if (ctx.Request.Headers.ContainsKey("Range")) res.StatusCode = 400;
                else await Serve(ctx, File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", "video-only.mp4")),
                    "\"video\"", Modified, ranges: false, contentType: "video/mp4");
                break;
            case "/range-unknown-total":
                if (ctx.Request.Headers.ContainsKey("Range"))
                {
                    res.StatusCode = 206;
                    res.Headers.ContentRange = "bytes 0-0/*";
                    res.ContentLength = 1;
                    await res.Body.WriteAsync(V1.AsMemory(0, 1));
                }
                else await Serve(ctx, V1, "\"p1\"", Modified, ranges: false);
                break;
            case "/norange-same-tag-changed": await Serve(ctx, V2, "\"p1\"", Modified, ranges: false); break;
            case "/reject-ranges":
            case "/reject-ranges-same-tag-changed":
                if (ctx.Request.Headers.ContainsKey("Range"))
                {
                    res.StatusCode = 416;
                    res.Headers.ContentRange = $"bytes */{V1.Length}";
                }
                else await Serve(ctx, path == "/reject-ranges" ? V1 : V2, "\"p1\"", Modified, ranges: false);
                break;
            case "/truncate-once": await Serve(ctx, V1, "\"p1\"", Modified, truncate: hit == 1 ? 0.6 : null); break;
            case "/norange-truncate-once": await Serve(ctx, V1, "\"p1\"", Modified, ranges: false, truncate: hit == 1 ? 0.6 : null); break;
            case "/no-validator-truncate-once":
            case "/no-validator-changed":
                await Serve(ctx, hit > 1 && path == "/no-validator-changed" ? Payloads.WithChangedTail(V1, V1.Length) : V1,
                    null, null, ranges: false, truncate: hit == 1 ? 0.6 : null);
                break;
            case "/expires-after-truncate":
                if (_reopened.ContainsKey(path) || ctx.Request.Query["token"] == "fresh") await Serve(ctx, V1, "\"p1\"", Modified);
                else if (hit == 1) await Serve(ctx, V1, "\"p1\"", Modified, truncate: 0.6);
                else res.StatusCode = 403;
                break;
            case "/expires-without-etag":
                // A same-size, same-time replacement is not strong-ETag identical if its ETag disappears.
                if (_reopened.ContainsKey(path) || ctx.Request.Query["token"] == "fresh") await Serve(ctx, V1, null, Modified);
                else if (hit == 1) await Serve(ctx, V1, "\"p1\"", Modified, truncate: 0.6);
                else res.StatusCode = 403;
                break;
            case "/authenticated-refresh":
                if (ctx.Request.Headers.Cookie == "session=refresh-secret") await Serve(ctx, V1, "\"p1\"", Modified);
                else res.StatusCode = 401;
                break;
            case "/changes-after-truncate":
                if (hit == 1) await Serve(ctx, V1, "\"p1\"", Modified, truncate: 0.6);
                else await Serve(ctx, V2, "\"p2\"", Modified);
                break;
            case "/flaky503":
                if (hit <= 2) { res.StatusCode = 503; res.Headers["Retry-After"] = "1"; }
                else await Serve(ctx, V1, "\"p1\"", Modified);
                break;
            case "/loop-a": res.StatusCode = 302; res.Headers.Location = "/loop-b"; break;
            case "/loop-b": res.StatusCode = 302; res.Headers.Location = "/loop-a"; break;
            case "/redirect": res.StatusCode = 302; res.Headers.Location = "/file"; break;
            case "/empty": // a zero-byte file whose server rejects any Range request
                if (ctx.Request.Headers.ContainsKey("Range")) res.StatusCode = 416;
                else { res.ContentLength = 0; res.ContentType = "application/octet-stream"; }
                break;
            case "/gone": res.StatusCode = 410; break;
            case "/notfound": res.StatusCode = 404; break;
            case "/html":
                res.ContentType = "text/html";
                const string htmlPage = "<html>Please sign in to the hotel Wi-Fi</html>";
                res.ContentLength = htmlPage.Length;
                await res.WriteAsync(htmlPage);
                break;
            case "/html-attachment":
                res.ContentType = "text/html";
                res.Headers["Content-Disposition"] = "attachment; filename=\"export.zip\"";
                await res.WriteAsync("<!DOCTYPE html><html>Please sign in to download.</html>");
                break;
            case "/mislabeled-html":
                res.ContentType = "application/octet-stream";
                res.Headers["Content-Disposition"] = "attachment; filename=\"export.zip\"";
                await res.WriteAsync("<!DOCTYPE html><html>Export unavailable.</html>");
                break;
            case "/gzip":
                res.Headers.ContentEncoding = "gzip";
                using (var packed = new MemoryStream())
                {
                    await using (var gz = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) await gz.WriteAsync(V1);
                    res.ContentLength = packed.Length;
                    await res.Body.WriteAsync(packed.ToArray());
                }
                break;
            case "/unknown-length": // no Content-Length, but ranges are honoured, so the length can be confirmed
                await ServeUnknownLength(ctx, V1, V1.Length);
                break;
            case "/unknown-length-short": // closes cleanly early, then a range probe proves bytes are missing
                await ServeUnknownLength(ctx, V1, V1.Length / 2);
                break;
            case "/chunked": // no Content-Length: the server streams until it is done
                res.ContentType = "application/octet-stream";
                for (int offset = 0; offset < V1.Length; offset += 32 * 1024)
                {
                    await res.Body.WriteAsync(V1.AsMemory(offset, Math.Min(32 * 1024, V1.Length - offset)));
                    await res.Body.FlushAsync();
                }
                break;
            case "/disposition":
                res.Headers.ContentDisposition = "attachment; filename=\"..\\..\\evil.txt\"";
                await Serve(ctx, V1, "\"p1\"", Modified);
                break;
            case "/badrange": // honest about the first block, then answers every later range from the wrong offset
                await Serve(ctx, V1, "\"p1\"", Modified, wrongStartAfterZero: true);
                break;
            case "/small-slow": await Serve(ctx, V1, "\"p1\"", Modified, delayPerChunkMs: 60); break;
            case "/small-slow-no-validator": await Serve(ctx, V1, null, Modified, delayPerChunkMs: 60); break;
            case "/slow": await Serve(ctx, V1, "\"p1\"", Modified, delayPerChunkMs: 15); break;
            case "/paced":
                await Serve(ctx, V1, "\"p1\"", Modified, delayPerChunkMs: 8, chunkSize: 128 * 1024);
                break;
            default: res.StatusCode = 404; break;
        }
    }

    // ---- HLS fixtures: five 100 kB segments; the expected output is their concatenation --------------------------------

    public const int SegmentCount = 5;
    public static byte[] HlsSegment(int index) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
        "Fixtures", "Media", $"ts-{index}.ts"));
    public static byte[] HlsExpected() => Enumerable.Range(0, SegmentCount).SelectMany(HlsSegment).ToArray();
    public static readonly byte[] HlsKey = Payloads.Make(16, 77);
    public static readonly byte[] HlsIv = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");

    private async Task HandleHls(HttpContext ctx, string path)
    {
        HttpResponse res = ctx.Response;
        async Task Text(string body)
        {
            res.ContentType = "application/vnd.apple.mpegurl";
            await res.WriteAsync(body);
        }
        if (HlsPlaylists.TryGetValue(path, out string? playlist))
        {
            await Text(playlist);
            return;
        }
        if (HlsFiles.TryGetValue(path, out byte[]? media))
        {
            res.ContentType = "application/octet-stream";
            res.ContentLength = media.Length;
            await res.Body.WriteAsync(media);
            return;
        }
        string Playlist(string header, bool endList = true)
        {
            var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:4", "#EXT-X-MEDIA-SEQUENCE:0" };
            if (header.Length > 0) lines.Add(header);
            for (int i = 0; i < SegmentCount; i++) { lines.Add("#EXTINF:4.0,"); lines.Add($"s{i}.ts"); }
            if (endList) lines.Add("#EXT-X-ENDLIST");
            return string.Join('\n', lines) + "\n";
        }

        switch (path)
        {
            case "/hls/master.m3u8":
                await Text("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=500000,RESOLUTION=640x360\nlow/index.m3u8\n" +
                           "#EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1920x1080\nplain/index.m3u8\n");
                return;
            case "/hls/plain/index.m3u8": await Text(Playlist("")); return;
            case "/hls/range-bad/index.m3u8":
                await Text("#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4.0,\n#EXT-X-BYTERANGE:100@50\ns0.ts\n#EXT-X-ENDLIST\n");
                return;
            case "/hls/range-bad/s0.ts":
                // A server claiming to return a byte range from the wrong offset.
                res.StatusCode = 206;
                res.Headers.ContentRange = "bytes 0-99/100000";
                res.ContentLength = 100;
                await res.Body.WriteAsync(HlsSegment(0).AsMemory(0, 100));
                return;

            case "/hls/low/index.m3u8": await Text("#EXTM3U\n#EXTINF:4.0,\nWRONG-QUALITY.ts\n#EXT-X-ENDLIST\n"); return;
            case "/hls/enc/index.m3u8": await Text(Playlist("#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x" + Convert.ToHexString(HlsIv))); return;
            case "/hls/drm/index.m3u8": await Text(Playlist("#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://key\",KEYFORMAT=\"com.apple.streamingkeydelivery\"")); return;
            case "/hls/live/index.m3u8": await Text(Playlist("", endList: false)); return;
            case "/hls/enc/key.bin": res.ContentType = "application/octet-stream"; await res.Body.WriteAsync(HlsKey); return;
        }

        if (path == "/hls/fmp4/index.m3u8")
        {
            await Text("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MAP:URI=\"av-init.mp4\"\n#EXTINF:1,\nav-1.m4s\n#EXTINF:1,\nav-2.m4s\n#EXTINF:1,\nav-3.m4s\n#EXT-X-ENDLIST\n"); return;
        }
        if (path.StartsWith("/hls/fmp4/", StringComparison.Ordinal))
        {
            string name = path.Split('/').Last();
            if (name is "av-init.mp4" or "av-1.m4s" or "av-2.m4s" or "av-3.m4s")
            {
                byte[] bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media", name));
                res.ContentType = "video/mp4"; res.ContentLength = bytes.Length; await res.Body.WriteAsync(bytes); return;
            }
        }

        string[] parts = path.Split('/');                       // /hls/<kind>/s<i>.ts
        if (parts.Length == 4 && parts[3].StartsWith('s') && int.TryParse(parts[3][1..^3], out int index) && index < SegmentCount)
        {
            byte[] data = HlsSegment(index);
            if (parts[2] == "enc")
            {
                using var aes = System.Security.Cryptography.Aes.Create();
                aes.Key = HlsKey;
                data = aes.EncryptCbc(data, HlsIv, System.Security.Cryptography.PaddingMode.PKCS7);
            }
            res.ContentType = "video/mp2t";
            res.ContentLength = data.Length;
            await res.Body.WriteAsync(data);
            return;
        }
        res.StatusCode = 404;
    }

    private static async Task Serve(HttpContext ctx, byte[] data, string? etag, DateTimeOffset? modified,
        bool ranges = true, double? truncate = null, bool wrongStartAfterZero = false, int delayPerChunkMs = 0,
        string? contentType = null, int chunkSize = 16 * 1024)
    {
        HttpResponse res = ctx.Response;
        long start = 0, end = data.Length - 1;
        bool partial = false;

        if (ranges && ctx.Request.Headers.TryGetValue("Range", out var header) && TryParseRange(header.ToString(), data.Length, out long s, out long e))
        {
            string? ifRange = ctx.Request.Headers["If-Range"].FirstOrDefault();
            bool ifRangeOk = ifRange is null || ifRange == etag || (modified is not null && ifRange == modified.Value.ToString("R"));
            if (ifRangeOk) { start = s; end = e; partial = true; }
        }

        long length = end - start + 1;
        if (partial)
        {
            res.StatusCode = 206;
            long reportedStart = wrongStartAfterZero && start > 0 ? start - 1 : start;
            res.Headers.ContentRange = $"bytes {reportedStart}-{end}/{data.Length}";
        }
        if (etag is not null) res.Headers.ETag = etag;
        if (modified is not null) res.Headers.LastModified = modified.Value.ToString("R");
        if (ranges) res.Headers.AcceptRanges = "bytes";
        res.ContentType = contentType ?? "application/octet-stream";
        res.ContentLength = length;

        long toSend = truncate is { } fraction ? (long)(length * fraction) : length;
        long sent = 0;
        while (sent < toSend)
        {
            int n = (int)Math.Min(chunkSize, toSend - sent);
            await res.Body.WriteAsync(data.AsMemory((int)(start + sent), n));
            await res.Body.FlushAsync();
            sent += n;
            if (delayPerChunkMs > 0) await Task.Delay(delayPerChunkMs);
        }
        if (truncate is not null) ctx.Abort();   // the connection dies mid-body
    }

    private static async Task ServeUnknownLength(HttpContext ctx, byte[] data, int initialLength)
    {
        HttpResponse response = ctx.Response;
        const string etag = "\"unknown-1\"";
        response.Headers.AcceptRanges = "bytes";
        response.Headers.ETag = etag;
        response.ContentType = "application/octet-stream";

        if (ctx.Request.Headers.TryGetValue("Range", out var header))
        {
            if (TryParseRange(header.ToString(), data.Length, out long start, out long end))
            {
                if (start > 0)
                {
                    string? ifRange = ctx.Request.Headers["If-Range"].FirstOrDefault();
                    if (ifRange is not null && ifRange != etag)
                    {
                        await response.Body.WriteAsync(data.AsMemory(0, initialLength));
                        return;
                    }

                    response.StatusCode = 206;
                    response.Headers.ContentRange = $"bytes {start}-{end}/{data.Length}";
                    response.ContentLength = end - start + 1;
                    await response.Body.WriteAsync(data.AsMemory((int)start, (int)(end - start + 1)));
                    return;
                }

                // Ignore the initial range-at-zero request so the client sees an unknown-length body.
            }
            else
            {
                response.StatusCode = 416;
                response.Headers["Content-Range"] = $"bytes */{data.Length}";
                return;
            }
        }

        await response.Body.WriteAsync(data.AsMemory(0, initialLength));
    }

    private static bool TryParseRange(string header, long total, out long start, out long end)
    {
        start = end = 0;
        if (!header.StartsWith("bytes=")) return false;
        string[] parts = header[6..].Split('-');
        if (parts.Length != 2 || !long.TryParse(parts[0], out start) || start >= total) return false;
        end = parts[1].Length == 0 ? total - 1 : Math.Min(long.Parse(parts[1]), total - 1);
        return end >= start;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

internal sealed class CloseDelimitedServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private Task? _serve;

    public byte[] Body { get; } = Payloads.Make(64 * 1024, 77);
    public string BaseUrl { get; private set; } = "";
    public string Url(string path) => BaseUrl + path;

    public Task StartAsync()
    {
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _serve = ServeAsync(_stop.Token);
        return Task.CompletedTask;
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        try
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync(ct);
            await using NetworkStream stream = client.GetStream();
            var request = new List<byte>(1024);
            byte[] next = new byte[1];
            while (request.Count < 32 * 1024)
            {
                if (await stream.ReadAsync(next, ct) == 0) return;
                request.Add(next[0]);
                int count = request.Count;
                if (count >= 4 && request[count - 4] == '\r' && request[count - 3] == '\n'
                    && request[count - 2] == '\r' && request[count - 1] == '\n') break;
            }

            byte[] headers = System.Text.Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\nConnection: close\r\nETag: \"close-1\"\r\nContent-Type: application/octet-stream\r\n\r\n");
            await stream.WriteAsync(headers, ct);
            await stream.WriteAsync(Body, ct);
            await stream.FlushAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (SocketException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        if (_serve is not null) await _serve;
        _stop.Dispose();
    }
}

/// <summary>An engine over a throw-away directory, tuned so tests run in seconds. Restart() simulates process death and relaunch.</summary>
internal sealed class Harness : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "vesper-tests-" + Guid.NewGuid().ToString("N")[..10]);
    public string Downloads => Path.Combine(Root, "downloads");
    public string Data => Path.Combine(Root, "data");
    public DownloadEngine Engine { get; private set; }

    private readonly Action<string, string, string, MediaOutput, CancellationToken>? _convertMedia;
    private readonly long _freeSpaceReserve;
    private readonly string? _proxyAddress;

    public Harness(Action<string>? failpoint = null, Action<EngineOptions>? tweak = null,
        Action<string, string, string, MediaOutput, CancellationToken>? convertMedia = null,
        long freeSpaceReserve = 64L * 1024 * 1024, string? proxyAddress = null, TimeSpan? stallTimeout = null)
    {
        _convertMedia = convertMedia;
        _freeSpaceReserve = freeSpaceReserve;
        _proxyAddress = proxyAddress;
        Directory.CreateDirectory(Downloads);
        Engine = Start(failpoint, tweak, stallTimeout);
    }

    private DownloadEngine Start(Action<string>? failpoint, Action<EngineOptions>? tweak, TimeSpan? stallTimeout = null)
    {
        var options = new EngineOptions
        {
            DataDirectory = Data,
            AllowPrivateNetworks = true,                 // the fault server is on loopback
            Proxy = _proxyAddress is null ? ProxyMode.Direct : ProxyMode.Custom,
            ProxyAddress = _proxyAddress,
            Retry = new RetryOptions { BaseDelay = TimeSpan.FromMilliseconds(40), MaxDelay = TimeSpan.FromMilliseconds(400), MaxAttempts = 6 },
            CheckpointBytes = 64 * 1024,
            CheckpointInterval = TimeSpan.FromMilliseconds(100),
            MinSegmentedSize = 256 * 1024,
            MinSplitBytes = 128 * 1024,
            RampInterval = TimeSpan.FromMilliseconds(150),
            StallTimeout = stallTimeout ?? TimeSpan.FromSeconds(5),
            Failpoint = failpoint,
            ConvertMedia = _convertMedia,
            DefaultFolder = Downloads,
            FreeSpaceReserve = _freeSpaceReserve
        };
        tweak?.Invoke(options);
        return DownloadEngine.Start(options);
    }

    public void Restart(Action<string>? failpoint = null, Action<EngineOptions>? tweak = null)
    {
        Engine.Dispose();
        Engine = Start(failpoint, tweak);
    }

    public void OwnFixturePartial(Guid id)
    {
        var jobs = (Dictionary<Guid, DownloadJob>)typeof(DownloadEngine)
            .GetField("_jobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(Engine)!;
        DownloadJob job = jobs[id];
        using var file = File.OpenHandle(job.PartialPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        string? identity = PathSafety.TemporaryFileIdentity(file);
        Engine.UpdateJob(job, saved => saved.PartialIdentity = identity);
    }

    public Guid Add(string url, string? name = null, string? sha256 = null, string? pieces = null, bool startNow = true)
    {
        AddResult result = Engine.Add(new AddRequest(url, FileName: name, ExpectedSha256: sha256, PieceMapJson: pieces, StartNow: startNow));
        Assert.True(result.Ok, result.Message);
        return result.JobId;
    }

    public async Task<JobSnapshot> WaitAsync(Guid id, Func<JobSnapshot, bool> done, int seconds = 30)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            JobSnapshot? s = Engine.Snapshot(id);
            if (s is not null && done(s)) return s;
            await Task.Delay(25);
        }
        JobSnapshot? last = Engine.Snapshot(id);
        throw new TimeoutException($"Timed out. Last state: {last?.State} {last?.Reason} {last?.Message}");
    }

    public Task<JobSnapshot> WaitForStateAsync(Guid id, JobState state, int seconds = 30) => WaitAsync(id, s => s.State == state, seconds);

    public string[] Files()
    {
        string staging = PartialFile.StagingFolder(Downloads);
        return Directory.Exists(staging)
            ? [.. Directory.GetFiles(Downloads), .. Directory.GetFiles(staging)]
            : Directory.GetFiles(Downloads);
    }

    public void Dispose()
    {
        Engine.Dispose();
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* a temp directory left behind is harmless */ }
    }
}
