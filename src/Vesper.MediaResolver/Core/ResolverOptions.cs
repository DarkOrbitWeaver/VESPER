using System.Net;

namespace Vesper.MediaResolver.Core;

/// <summary>All limits are enforced; none are advisory. Defaults are deliberately conservative.</summary>
public sealed class ResolverOptions
{
    public int MaxPageBytes { get; init; } = 6 * 1024 * 1024;
    public int MaxManifestBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxJsonBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxErrorBodyBytes { get; init; } = 256 * 1024;

    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>Whole-call deadline, including fallback, manifests, queueing and body reads.</summary>
    public TimeSpan DiscoveryTimeout { get; init; } = TimeSpan.FromSeconds(35);

    /// <summary>Called once per completed lookup; measurements contain no source URLs.</summary>
    public Action<DiscoveryMeasurement>? Measurement { get; init; }
    /// <summary>Optional development-only structured route observations. No URLs or credentials.</summary>
    public Action<DiscoveryDecision>? DevelopmentDecision { get; init; }

    /// <summary>Optional local, salted route-outcome history. No media addresses or credentials are stored.</summary>
    public string? RouteHistoryPath { get; init; }

    public int MaxRedirects { get; init; } = 5;
    public int MaxConcurrentRequests { get; init; } = 4;

    public int MaxCollectionItems { get; init; } = 500;
    public int MaxCollectionPages { get; init; } = 20;

    /// <summary>YouTube InnerTube client profiles to try, in order (see YouTubeClients). Repairs need no code change.</summary>
    public IReadOnlyList<string> YouTubeClients { get; init; } = ["visionos"];
    public int MaxSegmentsPerRepresentation { get; init; } = 50_000;
    public int MaxCandidatesPerPage { get; init; } = 24;
    public int MaxManifestsPerPage { get; init; } = 4;

    /// <summary>Directory containing hot-updated signed declarative extractor packs (%LOCALAPPDATA%\VESPER\rules).</summary>
    public string? RulePackDirectory { get; init; }

    /// <summary>Optional trusted P-256 public key for signed extractor packs.</summary>
    public string? RulePackPublicKeySpki { get; init; }

    /// <summary>Optional loopback-only local LLM endpoint (e.g. http://127.0.0.1:11434/api/generate) for obfuscated script synthesis.</summary>
    public Uri? LocalSemanticEndpoint { get; init; }
    public string LocalSemanticModel { get; init; } = "qwen2.5-coder:1.5b";

    /// <summary>Disables the private-network (SSRF) guard. Only for tests/loopback fixtures.</summary>
    public bool AllowPrivateNetworks { get; init; }

    /// <summary>
    /// When true the system proxy is used. Requests still pass URL and local DNS checks before reaching the proxy.
    /// </summary>
    public bool UseSystemProxy { get; init; }
    public Uri? ProxyAddress { get; init; }
    internal Func<string, CancellationToken, Task<IPAddress[]>>? ResolveHost { get; init; }

    public Func<Uri, DateTimeOffset?>? OriginRetryAt { get; init; }
    public Action<Uri, DateTimeOffset>? OriginThrottled { get; init; }

    public string UserAgent { get; init; } = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) VesperMediaResolver/0.1";

    /// <summary>Lazy metadata cache. Zero disables it. There is no timer: expiry is checked on access.</summary>
    public TimeSpan CacheTtl { get; init; } = TimeSpan.FromSeconds(90);
    public int CacheMaxEntries { get; init; } = 32;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Optional developer diagnostics. Messages never contain secrets (URLs are redacted).</summary>
    public Action<string>? Diagnostics { get; init; }
}
