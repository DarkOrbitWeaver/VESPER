using System.Text.Json;

namespace Vesper.Engine;

public sealed record BrowserBodyTrackSpec(string Role, string Container, long? Length = null, string? Codec = null, string? Language = null);

/// <summary>Commands for the browser-byte receiver, supporting single-stream, unknown-length streaming, and dual-track native remuxing.</summary>
public sealed record BrowserBodyRequest(
    string Operation,
    string TransferId,
    string? Origin = null,
    string? FileName = null,
    long? Length = null,
    long? Offset = null,
    byte[]? Bytes = null,
    string? Digest = null,
    bool Session = false,
    bool VerifyMp4 = false,
    bool Automatic = true,
    int TrackIndex = 0,
    IReadOnlyList<BrowserBodyTrackSpec>? Tracks = null,
    string? PageUrl = null,
    string? OutputContainer = null,
    bool VerifyWebm = false,
    long? ExpectedPlaybackMs = null);
