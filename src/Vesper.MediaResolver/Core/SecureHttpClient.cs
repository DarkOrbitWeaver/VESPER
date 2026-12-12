using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Vesper.MediaResolver.Formats;
using Vesper.MediaResolver.Utilities;
using Vesper.MediaResolver.Models;
using Vesper.MediaResolver.Security;
using Vesper.Shared;
using Vesper.MediaResolver.Discovery;

namespace Vesper.MediaResolver.Core;

public sealed record HttpTextResponse(
    Uri FinalUrl,
    int StatusCode,
    string Content,
    string? ContentType,
    IReadOnlyList<string> Cookies,
    bool IsText = true)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public CookieContainer SessionCookies { get; init; } = new();
    public bool IsSuccess => StatusCode is >= 200 and < 300;

    /// <summary>Returns this response or throws a typed <see cref="MediaResolverException"/> for non-2xx statuses.</summary>
    public HttpTextResponse EnsureSuccess() =>
        IsSuccess ? this : throw new MediaResolverException(MediaErrors.FromHttpStatus(StatusCode, FinalUrl));
}

public sealed record ProbeResult(Uri FinalUrl, int StatusCode, string? ContentType, long? ContentLength, bool AcceptsRanges, string? FileName)
{
    public bool IsSuccess => !InvalidExtent && StatusCode is 200 or 206;
    internal bool InvalidExtent { get; init; }
    internal string? StrongETag { get; init; }
}

public sealed record MediaRangeProbeResult(int StatusCode, bool IsValid, string Detail);

/// <summary>
/// The only component that touches the network. It enforces:
/// http/https only, no credentials in URLs, manual redirect following with per-hop validation (loops, downgrades, private hosts),
/// connect-time DNS filtering (defeats DNS rebinding), per-host credential scoping, response size caps, timeouts and a concurrency bound.
/// The underlying HttpClient is created once and shared; idle connections are recycled by the handler (no timers of our own).
/// </summary>
public sealed class SecureHttpClient : IDisposable
{
    private readonly ResolverOptions _o;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _gate;
    private readonly OriginAwareProxy? _originAwareProxy;
    private readonly bool _validateProxyDns;
    private int _requests;

    public int RequestCount => Volatile.Read(ref _requests);

    public SecureHttpClient(ResolverOptions options, HttpMessageHandler? handlerOverride = null)
    {
        _o = options;
        _validateProxyDns = handlerOverride is null && (options.UseSystemProxy || options.ProxyAddress is not null) && !options.AllowPrivateNetworks;
        _gate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentRequests));
        OriginAwareProxy? originAwareProxy = null;
        HttpMessageHandler handler = handlerOverride ?? CreateHandler(options, out originAwareProxy);
        _originAwareProxy = originAwareProxy;
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan // per-request timeouts are applied through linked tokens
        };
    }

    private static SocketsHttpHandler CreateHandler(ResolverOptions o, out OriginAwareProxy? originAwareProxy)
    {
        bool useProxy = o.UseSystemProxy || o.ProxyAddress is not null;
        IWebProxy? proxy = o.ProxyAddress is { } address ? new WebProxy(address) : useProxy ? HttpClient.DefaultProxy : null;
        originAwareProxy = useProxy ? new OriginAwareProxy(proxy!) : null;
        var h = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20),
            MaxConnectionsPerServer = 8,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            UseProxy = useProxy,
            Proxy = originAwareProxy
        };
        if (!h.UseProxy && !o.AllowPrivateNetworks)
            h.ConnectCallback = ConnectFilteredAsync;
        return h;
    }

    /// <summary>Resolves DNS ourselves and refuses to connect to non-public addresses (every answer is checked).</summary>
    private static async ValueTask<Stream> ConnectFilteredAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        string host = ctx.DnsEndPoint.Host;
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);

        var allowed = addresses.Where(IpAddressClassifier.IsPublic).ToArray();
        if (allowed.Length == 0)
            throw new MediaResolverException(MediaErrors.Blocked($"Host '{host}' resolves only to non-public addresses"));

        return await NetworkConnector.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
    }

    // public API
    public async Task<HttpTextResponse> GetStringAsync(
        Uri url, MediaRequestContext? ctx, CancellationToken ct, int? maxBytes = null, string? accept = null, bool allowBinaryManifest = false)
    {
        using var resp = await SendAsync(HttpMethod.Get, url, ctx, ct, req =>
        {
            if (accept is not null) req.Headers.TryAddWithoutValidation("Accept", accept);
            if (ctx?.AcceptLanguage is null) req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.8");
        }).ConfigureAwait(false);

        Uri final = resp.RequestMessage?.RequestUri ?? url;
        string? ctype = resp.Content.Headers.ContentType?.MediaType;
        int status = (int)resp.StatusCode;
        var cookies = resp.Headers.TryGetValues("Set-Cookie", out var raw)
            ? raw.Select(NameValuePart).Where(c => c.Length > 0).ToList()
            : new List<string>();

        var sessionCookies = new CookieContainer();
        if (raw is not null)
            foreach (string header in raw)
                try { sessionCookies.SetCookies(final, header); } catch (CookieException) { }

        if (status < 400 && ctype is not null && !IsTextual(ctype)
            && !(allowBinaryManifest && maxBytes.HasValue && ctype is "application/octet-stream" or "binary/octet-stream"))
            return new HttpTextResponse(final, status, "", ctype, cookies, IsText: false) { SessionCookies = sessionCookies };

        int limit = status >= 400 ? _o.MaxErrorBodyBytes : maxBytes ?? _o.MaxPageBytes;
        string body = await ReadResponseTextAsync(resp, limit, ct).ConfigureAwait(false);
        return new HttpTextResponse(final, status, body, ctype, cookies) { SessionCookies = sessionCookies };
    }

    /// <summary>
    /// Fetches a bounded JPEG/PNG/GIF thumbnail using the SAME validated HTTP path as discovery.
    /// Never follows unchecked redirects, forwards cookies, or exposes a generic binary fetch to page code.
    /// </summary>
    public async Task<byte[]?> GetThumbnailAsync(Uri url, CancellationToken ct, int maxBytes = 768 * 1024)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_o.RequestTimeout);
        ct = timeout.Token;
        using var response = await SendAsync(HttpMethod.Get, url, null, ct, req =>
            req.Headers.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/gif")).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not ("image/jpeg" or "image/png" or "image/gif")) return null;
        if (response.Content.Headers.ContentLength is long length && length > maxBytes) return null;
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var result = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int count = await body.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (count == 0) break;
            if (result.Length + count > maxBytes) return null;
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    /// <summary>
    /// POSTs a small JSON body to an API endpoint through the same validated path as GET (URL policy, connect-time
    /// DNS filtering, per-hop redirect checks, timeouts, response caps). Credentials follow the context's host scoping.
    /// </summary>
    public async Task<HttpTextResponse> PostJsonAsync(Uri url, string json, MediaRequestContext? ctx,
        IReadOnlyDictionary<string, string>? headers, CancellationToken ct, int? maxBytes = null)
    {
        if (json.Length > 64 * 1024) throw new MediaResolverException(MediaErrors.TooLarge("JSON request body exceeds 64 KiB"));
        using var resp = await SendAsync(HttpMethod.Post, url, ctx, ct, req =>
        {
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (headers is not null)
                foreach (var kv in headers) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            if (ctx?.AcceptLanguage is null) req.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.8");
        }).ConfigureAwait(false);
        int status = (int)resp.StatusCode;
        int limit = status >= 400 ? _o.MaxErrorBodyBytes : maxBytes ?? _o.MaxJsonBytes;
        string body = await ReadResponseTextAsync(resp, limit, ct).ConfigureAwait(false);
        return new HttpTextResponse(resp.RequestMessage?.RequestUri ?? url, status, body, resp.Content.Headers.ContentType?.MediaType, []);
    }

    /// <summary>Requests and verifies exactly one byte at the requested offset.</summary>
    public async Task<MediaRangeProbeResult> ProbeExactRangeAsync(Uri url, MediaRequestContext? ctx, long offset, CancellationToken ct)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var resp = await SendAsync(HttpMethod.Get, url, ctx, ct,
            req => req.Headers.Range = new RangeHeaderValue(offset, offset)).ConfigureAwait(false);
        int status = (int)resp.StatusCode;
        if (status != (int)HttpStatusCode.PartialContent)
            return new(status, false, $"HTTP {status}; a one-byte 206 response was required");
        if (resp.Content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return new(status, false, "the server encoded the ranged representation");
        ContentRangeHeaderValue? range = resp.Content.Headers.ContentRange;
        if (range is null || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            || range.From != offset || range.To != offset || range.Length is long total && total <= offset)
            return new(status, false, "Content-Range did not identify the requested byte");
        if (resp.Content.Headers.ContentLength is long declared && declared != 1)
            return new(status, false, $"Content-Length was {declared}, expected one byte");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_o.RequestTimeout);
        try
        {
            await using Stream body = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] sample = new byte[2];
            int read = await body.ReadAsync(sample.AsMemory(0, resp.Content.Headers.ContentLength == 1 ? 1 : 2), timeout.Token).ConfigureAwait(false);
            if (read == 0) return new(status, false, "the ranged body contained no byte");
            if (read > 1) return new(status, false, "the ranged body contained more than one byte");
            if (resp.Content.Headers.ContentLength is null
                && await body.ReadAsync(sample.AsMemory(1, 1), timeout.Token).ConfigureAwait(false) != 0)
                return new(status, false, "the ranged body contained more than one byte");
            return new(status, true, $"HTTP 206, bytes {range.From}-{range.To}{(range.Length is long size ? $"/{size}" : "")}; one byte verified");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new MediaResolverException(MediaErrors.Network("Timed out reading the one-byte media range")); }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        { throw new MediaResolverException(MediaErrors.Network("Could not read the one-byte media range")); }
    }

    /// <summary>Status-only compatibility wrapper. Use <see cref="ProbeExactRangeAsync"/> when validating a media source.</summary>
    public async Task<int> ProbeRangeAsync(Uri url, MediaRequestContext? ctx, long offset, CancellationToken ct) =>
        (await ProbeExactRangeAsync(url, ctx, offset, ct).ConfigureAwait(false)).StatusCode;

    /// <summary>HEAD first; if the server refuses, a 1-byte ranged GET. The body is never downloaded.</summary>
    public async Task<ProbeResult> ProbeAsync(Uri url, MediaRequestContext? ctx, CancellationToken ct)
    {
        try
        {
            using var head = await SendAsync(HttpMethod.Head, url, ctx, ct, null).ConfigureAwait(false);
            var r = ToProbe(head, url);
            if (r.IsSuccess && r.ContentType is not null) return r;
            // Only a missing HEAD implementation (or incomplete successful
            // metadata) justifies a second request. A refusal is the verdict.
            if (!r.IsSuccess && r.StatusCode is not (405 or 501)) return r;
        }
        catch (MediaResolverException ex) when (ex.Error.Code == MediaErrorCode.NetworkFailure) { /* fall back to ranged GET */ }

        return await ProbeGetAsync(url, ctx, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> from the start of a file with one ranged GET.
    /// A finite identity response that ignores Range gets the same bounded prefix read.
    /// </summary>
    internal async Task<(ProbeResult Probe, byte[]? Start)> ProbeWithStartAsync(Uri url, MediaRequestContext? ctx, int maxBytes, CancellationToken ct, bool retryForbidden = true)
    {
        HttpResponseMessage get;
        try
        {
            get = await SendProbeGetAsync(url, ctx, maxBytes - 1, ct, retryForbidden).ConfigureAwait(false);
        }
        catch (MediaResolverException ex) when (ex.Error.Code == MediaErrorCode.NetworkFailure)
        {
            return (await ProbeAsync(url, ctx, ct).ConfigureAwait(false), null);
        }
        using (get)
        {
            var headers = get.Content.Headers;
            var probe = ToProbe(get, url);
            bool identity = headers.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase));
            if (get.StatusCode == HttpStatusCode.PartialContent && identity
                && headers.ContentRange is { From: 0, To: long last, Length: > 0 } range
                && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                && last >= 0 && last < Math.Min(maxBytes, range.Length!.Value)
                && (headers.ContentLength is not long declared || declared == last + 1))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_o.RequestTimeout);
                try
                {
                    await using Stream body = await get.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    byte[] bytes = new byte[(int)(last + 1)];
                    await body.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                    return (probe, bytes);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException
                    || ex is OperationCanceledException && !ct.IsCancellationRequested)
                { return (probe with { InvalidExtent = true, ContentLength = null }, null); }
            }
            if (get.StatusCode == HttpStatusCode.OK && !headers.Contains("Content-Range"))
            {
                // Keep the same cap even when the origin ignores Range.
                string? container = CodecInfo.ContainerFromMime(probe.ContentType?.ToLowerInvariant())
                    ?? UrlUtil.Extension(probe.FinalUrl) ?? UrlUtil.Extension(url);
                if (identity && headers.ContentLength is > 0 && container is ("mp4" or "m4a" or "m4v" or "mov" or "webm"))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(_o.RequestTimeout);
                    try
                    {
                        await using Stream body = await get.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                        byte[] bytes = new byte[(int)Math.Min(maxBytes, headers.ContentLength.Value)];
                        await body.ReadExactlyAsync(bytes, timeout.Token).ConfigureAwait(false);
                        return (probe with { AcceptsRanges = false }, bytes);
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException
                        || ex is OperationCanceledException && !ct.IsCancellationRequested)
                    { return (probe with { InvalidExtent = true, ContentLength = null, AcceptsRanges = false }, null); }
                }
                return (probe with { AcceptsRanges = false, ContentLength = identity ? probe.ContentLength : null }, null);
            }
            if (get.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent)
                return (probe with { InvalidExtent = true, ContentLength = null, AcceptsRanges = false }, null);
            if (get.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented or HttpStatusCode.RequestedRangeNotSatisfiable))
                return (probe, null);
        }
        // Compatibility with servers that reject range GETs but serve HEAD/normal GET.
        return (await ProbeAsync(url, ctx, ct).ConfigureAwait(false), null);
    }

    // A missing validator is not permission to combine independent responses.
    // Accept one complete, identity-encoded response and compare its prefix to
    // the original observation. The caller binds its full digest to publication.
    internal sealed record WholeProof(string Digest, byte[] Prefix, byte[]? Tail,
        Mp4Layout? Layout, IReadOnlyList<string>? PayloadFingerprints);

    internal async Task<WholeProof?> ReadCompleteForProofAsync(Uri url, MediaRequestContext? ctx, ProbeResult probe,
        byte[] prefix, long? tailOffset, CancellationToken ct)
    {
        const int maxProofBytes = 64 * 1024 * 1024;
        if (probe.ContentLength is not (> 0 and <= maxProofBytes) || prefix.Length == 0) return null;
        int length = (int)probe.ContentLength.Value;
        using var response = await SendAsync(HttpMethod.Get, url, ctx, ct,
            req => req.Headers.Range = new RangeHeaderValue(0, length - 1)).ConfigureAwait(false);
        var headers = response.Content.Headers;
        bool wholeRange = response.StatusCode == HttpStatusCode.PartialContent
            && headers.ContentRange is { From: 0, To: long last, Length: long total } range
            && range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) && last == length - 1 && total == length;
        bool wholeBody = response.StatusCode == HttpStatusCode.OK && !headers.Contains("Content-Range")
            && headers.ContentLength == length;
        if ((!wholeRange && !wholeBody) || (response.RequestMessage?.RequestUri ?? url) != probe.FinalUrl
            || headers.ContentLength is long declared && declared != length
            || !string.Equals(headers.ContentType?.MediaType, probe.ContentType, StringComparison.OrdinalIgnoreCase)
            || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_o.RequestTimeout);
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            // Preserve the previous small-file metadata coverage. For large files
            // retain only the verified prefix and an explicitly located MP4 tail.
            int retained = length <= 8 * 1024 * 1024 ? length : prefix.Length;
            byte[] data = new byte[retained];
            byte[]? tail = retained < length && tailOffset is long offset && offset >= retained
                && offset < length && length - offset <= 256 * 1024 ? new byte[length - (int)offset] : null;
            await body.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
            if (!data.AsSpan().StartsWith(prefix)) return null;
            var scanner = prefix.Length >= 8 && (prefix.AsSpan(4, 4).SequenceEqual("ftyp"u8)
                || prefix.AsSpan(4, 4).SequenceEqual("styp"u8) || prefix.AsSpan(4, 4).SequenceEqual("moov"u8))
                ? new Mp4HeaderFacts.ProofScanner(length) : null;
            scanner?.Append(data);
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(data);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int position = retained;
                while (position < length)
                {
                    int n = await body.ReadAsync(buffer.AsMemory(0, Math.Min(64 * 1024, length - position)), timeout.Token).ConfigureAwait(false);
                    if (n == 0) return null;
                    hash.AppendData(buffer, 0, n);
                    scanner?.Append(buffer.AsSpan(0, n));
                    if (tail is not null && tailOffset is long from && position + n > from)
                    {
                        int skip = (int)Math.Max(0, from - position);
                        buffer.AsSpan(skip, n - skip).CopyTo(tail.AsSpan((int)Math.Max(0, position - from)));
                    }
                    position += n;
                }
                if (await body.ReadAsync(buffer.AsMemory(0, 1), timeout.Token).ConfigureAwait(false) != 0) return null;
                return new(Convert.ToHexString(hash.GetHashAndReset()), data, tail, scanner?.Layout, scanner?.Samples);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    internal async Task<byte[]?> ReadStartAsync(Uri url, MediaRequestContext? ctx, ProbeResult probe, int maxBytes,
        CancellationToken ct)
        => await ReadBoundedRangeAsync(url, ctx, probe, 0, maxBytes, ct).ConfigureAwait(false);

    internal async Task<byte[]?> ReadBoundedRangeAsync(Uri url, MediaRequestContext? ctx, ProbeResult probe,
        long offset, int maxBytes, CancellationToken ct)
    {
        if (offset < 0 || maxBytes <= 0 || maxBytes > 1024 * 1024
            || probe.ContentLength is not long length || offset >= length
            || offset > 0 && probe.StrongETag is null) return null;
        long end = offset + Math.Min(maxBytes, length - offset) - 1;
        using var get = await SendAsync(HttpMethod.Get, url, ctx, ct,
            req => req.Headers.Range = new RangeHeaderValue(offset, end)).ConfigureAwait(false);
        var headers = get.Content.Headers;
        if (get.StatusCode != HttpStatusCode.PartialContent
            || headers.ContentRange is not { From: long first, To: long last, Length: long total } range
            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
            || first != offset || last != end || last < first
            || headers.ContentLength is long declared && declared != last - first + 1
            || (get.RequestMessage?.RequestUri ?? url) != probe.FinalUrl
            || probe.ContentLength is long expected && expected != total
            || probe.StrongETag is { } expectedTag && get.Headers.ETag?.ToString() != expectedTag
            || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_o.RequestTimeout);
        try
        {
            await using Stream body = await get.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            byte[] buffer = new byte[(int)(last - first + 1)];
            int read = 0;
            while (read < buffer.Length)
            {
                int count = await body.ReadAsync(buffer.AsMemory(read), timeout.Token).ConfigureAwait(false);
                if (count == 0) return null;
                read += count;
            }
            return buffer;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    internal async Task<ProbeResult> ProbeGetAsync(Uri url, MediaRequestContext? ctx, CancellationToken ct)
    {
        using var get = await SendProbeGetAsync(url, ctx, 0, ct).ConfigureAwait(false);
        var headers = get.Content.Headers;
        var probe = ToProbe(get, url);
        if (get.StatusCode == HttpStatusCode.PartialContent &&
            (headers.ContentRange is not { From: 0, To: 0, Length: > 0 } range
                || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase)
                || headers.ContentLength is not (null or 1)
                || headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase))))
            return probe with { InvalidExtent = true, ContentLength = null, AcceptsRanges = false };
        if (get.StatusCode == HttpStatusCode.OK && headers.Contains("Content-Range"))
            return probe with { InvalidExtent = true, ContentLength = null, AcceptsRanges = false };
        return probe;
    }

    private async Task<HttpResponseMessage> SendProbeGetAsync(Uri url, MediaRequestContext? ctx, long end, CancellationToken ct, bool retryForbidden = true)
    {
        var response = await SendAsync(HttpMethod.Get, url, ctx, ct,
            req => req.Headers.Range = new RangeHeaderValue(0, end)).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.BadRequest &&
            !(retryForbidden && response.StatusCode == HttpStatusCode.Forbidden)) return response;

        // Some origins reject Range but serve an ordinary GET. Callers read headers or a bounded prefix.
        response.Dispose();
        return await SendAsync(HttpMethod.Get, url, ctx, ct, null).ConfigureAwait(false);
    }

    private static ProbeResult ToProbe(HttpResponseMessage resp, Uri fallbackUrl)
    {
        var h = resp.Content.Headers;
        long? length = null;
        if (h.ContentRange?.Length is { } total) length = total;
        else if (resp.StatusCode == HttpStatusCode.OK) length = h.ContentLength;

        bool ranges = resp.StatusCode == HttpStatusCode.PartialContent ||
                      resp.Headers.AcceptRanges.Contains("bytes");
        return new ProbeResult(resp.RequestMessage?.RequestUri ?? fallbackUrl, (int)resp.StatusCode,
            h.ContentType?.MediaType, length, ranges,
            (h.ContentDisposition?.FileNameStar ?? h.ContentDisposition?.FileName)?.Trim('"'))
        {
            StrongETag = resp.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*" && tag.Tag.Length <= 256
                && h.ContentEncoding.All(value => value.Equals("identity", StringComparison.OrdinalIgnoreCase))
                ? tag.ToString() : null
        };
    }

    // internals
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, Uri url, MediaRequestContext? ctx, CancellationToken ct, Action<HttpRequestMessage>? configure)
    {
        ctx ??= MediaRequestContext.Empty;
        HashSet<string>? visited = null;
        Uri initialUrl = url;
        bool crossedOrigin = false;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        bool leased = false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_o.RequestTimeout);

            for (int hop = 0; ; hop++)
            {
                UrlValidator.EnsureAllowed(url, _o);
                if (hop != 0)
                {
                    visited ??= new HashSet<string>(StringComparer.Ordinal) { initialUrl.AbsoluteUri };
                    if (!visited.Add(url.AbsoluteUri))
                        throw new MediaResolverException(MediaErrors.Network("Redirect loop detected", retry: false));
                }
                if (_o.OriginRetryAt?.Invoke(url) is { } deferred && deferred > _o.TimeProvider.GetUtcNow())
                    throw new MediaResolverException(MediaErrors.RateLimited("This origin is cooling down") with { RetryAt = deferred });
                IPAddress? proxyAddress = null;
                if (_validateProxyDns)
                {
                    try
                    {
                        proxyAddress = await ValidateProxyDestinationAsync(url, cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new MediaResolverException(MediaErrors.Network("Timed out verifying the proxy destination in DNS"));
                    }
                }

                using var req = new HttpRequestMessage(method, url);
                req.Headers.TryAddWithoutValidation("User-Agent", ctx.UserAgent ?? _o.UserAgent);
                foreach (var kv in ctx.HeadersFor(url))
                {
                    if (crossedOrigin && kv.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (kv.Key == "User-Agent") { req.Headers.Remove("User-Agent"); }
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                }
                configure?.Invoke(req);
                if (proxyAddress is not null)
                    _originAwareProxy!.PinRequest(req, url, proxyAddress);

                Interlocked.Increment(ref _requests);
                DiscoveryTrace.Current.Value?.RequestStarted();
                _o.Diagnostics?.Invoke($"{method} {UrlRedactor.Redact(url)}");

                HttpResponseMessage resp;
                try
                {
                    resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new MediaResolverException(MediaErrors.Network($"Timeout contacting {UrlRedactor.Redact(url)}"));
                }
                catch (HttpRequestException ex)
                {
                    for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
                        if (inner is MediaResolverException mre) throw mre;
                    throw new MediaResolverException(MediaErrors.Network($"{ex.GetType().Name} contacting {UrlRedactor.Redact(url)}"));
                }
                if (proxyAddress is not null) req.RequestUri = url;

                var status = resp.StatusCode;
                if (status == HttpStatusCode.TooManyRequests || status == HttpStatusCode.ServiceUnavailable && resp.Headers.RetryAfter is not null)
                {
                    DateTimeOffset now = _o.TimeProvider.GetUtcNow();
                    TimeSpan delay = resp.Headers.RetryAfter?.Delta ?? (resp.Headers.RetryAfter?.Date - now) ?? TimeSpan.FromSeconds(30);
                    DateTimeOffset until = now.AddTicks(Math.Clamp(delay.Ticks, 0, DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks));
                    _o.OriginThrottled?.Invoke(url, until);
                    string origin = url.GetLeftPart(UriPartial.Authority);
                    _o.Diagnostics?.Invoke($"HTTP {(int)status} from {origin}. Retry at {until:O}.");
                    resp.Dispose();
                    throw new MediaResolverException(MediaErrors.RateLimited($"HTTP {(int)status} from {origin}")
                        with { RetryAt = until, HttpStatus = (int)status });
                }
                if (status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                    && resp.Headers.Location is { } location)
                {
                    resp.Dispose();
                    if (hop >= _o.MaxRedirects)
                        throw new MediaResolverException(MediaErrors.Network("Too many redirects", retry: false));
                    var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (url.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp)
                        throw new MediaResolverException(MediaErrors.Blocked("Redirect downgrades https to http"));
                    if (method != HttpMethod.Get && method != HttpMethod.Head && !HasSameOrigin(url, next))
                        throw new MediaResolverException(MediaErrors.Blocked("Refusing to forward a request body across origins"));
                    if (status == HttpStatusCode.SeeOther && method != HttpMethod.Get && method != HttpMethod.Head)
                    {
                        method = HttpMethod.Get;
                        configure = null; // The POST body and request-specific headers do not belong to the retrieval.
                    }
                    crossedOrigin |= !HasSameOrigin(url, next);
                    url = next; // the next loop iteration re-validates it and re-filters credentials for the new host
                    continue;
                }
                resp.Content = new LeasedContent(resp.Content, _gate);
                leased = true;
                return resp;
            }
        }
        finally
        {
            if (!leased) _gate.Release();
        }
    }

    private async Task<IPAddress> ValidateProxyDestinationAsync(Uri uri, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(uri.IdnHost, out IPAddress? literal)
                ? [literal]
                : _o.ResolveHost is { } resolveHost
                    ? await resolveHost(uri.IdnHost, ct).ConfigureAwait(false)
                    : await Dns.GetHostAddressesAsync(uri.IdnHost, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new MediaResolverException(MediaErrors.Network("Could not verify the proxy destination in DNS."));
        }

        if (addresses.Length == 0 || addresses.Any(address => !IpAddressClassifier.IsPublic(address)))
            throw new MediaResolverException(MediaErrors.Blocked("The proxy destination must resolve to public addresses."));

        return addresses.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork) ?? addresses[0];
    }

    private async Task<string> ReadResponseTextAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        try
        {
            return await ReadLimitedAsync(resp, maxBytes, ct).ConfigureAwait(false);
        }
        catch (MediaResolverException ex) when ((int)resp.StatusCode >= 400
            && ex.Error.Code == MediaErrorCode.ResponseTooLarge)
        {
            // The server's refusal is authoritative. Oversized error pages
            // need not be retained, and must not hide rate limits or login requirements.
            return "";
        }
    }

    private async Task<string> ReadLimitedAsync(HttpResponseMessage resp, int maxBytes, CancellationToken ct)
    {
        long? declared = resp.Content.Headers.ContentLength;
        if (declared > maxBytes)
            throw new MediaResolverException(MediaErrors.TooLarge($"Content-Length {declared} exceeds limit {maxBytes}"));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_o.RequestTimeout * 2);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream(declared is > 0 ? (int)Math.Min(declared.Value, maxBytes) : 16 * 1024);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    throw new MediaResolverException(MediaErrors.TooLarge($"Body exceeds limit {maxBytes}"));
                ms.Write(buffer, 0, read);
            }
            string s = GetEncoding(resp.Content.Headers.ContentType?.CharSet).GetString(ms.GetBuffer(), 0, (int)ms.Length);
            return s.Length > 0 && s[0] == '\uFEFF' ? s[1..] : s;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MediaResolverException(MediaErrors.Network("Timed out reading response body"));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new MediaResolverException(MediaErrors.Network($"Body read failed"));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Encoding GetEncoding(string? charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return Encoding.UTF8;
        try { return Encoding.GetEncoding(charset.Trim('"', '\'', ' ')); }
        catch (ArgumentException) { return Encoding.UTF8; }
    }

    private static bool IsTextual(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) ||
        mediaType.Contains("dash", StringComparison.OrdinalIgnoreCase);

    private static bool HasSameOrigin(Uri first, Uri second) =>
        first.Scheme.Equals(second.Scheme, StringComparison.OrdinalIgnoreCase)
        && first.IdnHost.Equals(second.IdnHost, StringComparison.OrdinalIgnoreCase)
        && first.Port == second.Port;

    private static string NameValuePart(string setCookie)
    {
        int semi = setCookie.IndexOf(';');
        string nv = (semi < 0 ? setCookie : setCookie[..semi]).Trim();
        return nv.Contains('=') && nv.Length < 4096 ? nv : "";
    }

    // The response owns its concurrency permit until its body is consumed/disposed, not merely until headers arrive.
    private sealed class LeasedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private SemaphoreSlim? _lease;
        internal LeasedContent(HttpContent inner, SemaphoreSlim lease)
        {
            _inner = inner;
            _lease = lease;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => _inner.CopyToAsync(stream);
        protected override Task<Stream> CreateContentReadStreamAsync() => _inner.ReadAsStreamAsync();
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken ct) => _inner.ReadAsStreamAsync(ct);
        protected override bool TryComputeLength(out long length)
        {
            length = _inner.Headers.ContentLength ?? 0;
            return _inner.Headers.ContentLength is not null;
        }
        protected override void Dispose(bool disposing)
        {
            try { if (disposing) _inner.Dispose(); }
            finally { Interlocked.Exchange(ref _lease, null)?.Release(); base.Dispose(disposing); }
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        // Do not dispose the managed semaphore: a closing response may still return its lease.
    }
}
