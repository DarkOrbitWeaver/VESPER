using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class BridgeUtf8FrameTests
{
    [Theory]
    [InlineData("media-options", "true", true)]
    [InlineData("media-source-options", "true", true)]
    [InlineData("media-range-options", "true", true)]
    [InlineData("media-group-options", "true", true)]
    [InlineData("media-options", "\"true\"", false)]
    [InlineData("media-source-options", "\"true\"", false)]
    [InlineData("media-select", "true", false)]
    [InlineData("submit", "true", false)]
    public void Speculative_intent_only_accepts_boolean_on_discovery_routes(string type, string value, bool valid)
    {
        string extra = type switch
        {
            "media-source-options" => ",\"candidates\":[{\"url\":\"https://cdn.example.test/video.mp4\",\"kind\":\"direct\"}]",
            "media-range-options" => ",\"candidates\":[{\"url\":\"https://cdn.example.test/video.mp4\",\"kind\":\"direct\",\"observedLength\":1024}]",
            "media-group-options" => ",\"candidates\":[{\"url\":\"https://cdn.example.test/v.mp4\",\"kind\":\"direct\"},{\"url\":\"https://cdn.example.test/a.m4a\",\"kind\":\"direct\"}]",
            _ => ""
        };
        string json = "{\"v\":" + BridgeProtocol.Version + ",\"id\":\"speculative\",\"type\":\"" + type +
            "\",\"url\":\"https://example.test/video\"" + extra + ",\"speculativeMedia\":" + value + "}";
        Assert.Equal(valid, BridgeProtocol.TryParse(json, out var request, out _));
        if (valid) Assert.True(request!.SpeculativeMedia);
    }

    [Theory]
    [InlineData("media-options", "true", "", true)]
    [InlineData("media-options", "\"true\"", "", false)]
    [InlineData("media-picker", "true", "", false)]
    [InlineData("media-options", "true", ",\"pageTitle\":\"player\"", false)]
    [InlineData("media-options", "true", ",\"firstVerifiedFormat\":true", false)]
    [InlineData("media-options", "true", ",\"speculativeMedia\":true", false)]
    [InlineData("media-options", "true", ",\"candidates\":[{\"url\":\"https://cdn.example.test/file.mp4\",\"kind\":\"direct\"}]", false)]
    public void UrlOnlyLookupUsesTheUnmodifiedAddressWithoutBrowserHints(string type, string value, string extra, bool valid)
    {
        const string address = "https://example.test/watch?episode=7&lang=en#part";
        string json = "{\"v\":" + BridgeProtocol.Version + ",\"id\":\"url-only\",\"type\":\"" + type
            + "\",\"url\":\"" + address + "\",\"urlOnly\":" + value + extra + "}";
        Assert.Equal(valid, BridgeProtocol.TryParse(json, out var request, out _));
        if (valid)
        {
            Assert.True(request!.UrlOnly);
            Assert.Equal(address, request.Url);
            Assert.Empty(request.Candidates!);
            Assert.Null(request.MediaAuth);
        }
    }

    [Fact]
    public void PromotionRequiresExactNonemptySessionTokenAndCannotSubmit()
    {
        string token = Guid.NewGuid().ToString("N");
        string json = "{\"v\":" + BridgeProtocol.Version + ",\"id\":\"promote-session\",\"type\":\"media-session-promote\",\"mediaSession\":\"" + token + "\"}";
        Assert.True(BridgeProtocol.TryParse(json, out var request, out var error), error);
        Assert.Equal(Guid.Parse(token), request!.MediaSession);
        Assert.Null(request.FormatChoice);
        Assert.Empty(request.Items);
        Assert.False(BridgeProtocol.TryParse(json.Replace(token, Guid.Empty.ToString("N")), out _, out _));
    }

    [Theory]
    [InlineData("media-options", "true", true)]
    [InlineData("media-options", "false", true)]
    [InlineData("media-options", "\"true\"", false)]
    [InlineData("media-source-options", "true", false)]
    [InlineData("media-picker", "true", false)]
    public void First_format_intent_is_explicit_and_ordinary_lookup_only(string type, string value, bool valid)
    {
        string json = "{\"v\":" + BridgeProtocol.Version + ",\"id\":\"first-format\",\"type\":\"" + type +
            "\",\"url\":\"https://www.tiktok.com/@fixture/video/7234567890123456789\",\"firstVerifiedFormat\":" + value + "}";
        Assert.Equal(valid, BridgeProtocol.TryParse(json, out var request, out _));
        if (valid) Assert.Equal(value == "true", request!.FirstVerifiedFormat);
    }

    [Theory]
    [InlineData("media-review-open", "true", true)]
    [InlineData("media-review-open", "\"true\"", false)]
    [InlineData("media-picker", "true", true)]
    [InlineData("media-picker", "false", true)]
    [InlineData("media-picker", "\"true\"", false)]
    [InlineData("media-options", "true", false)]
    public void Collection_review_intent_is_explicit_and_picker_only(string type, string value, bool valid)
    {
        string json = "{\"v\":" + BridgeProtocol.Version + ",\"id\":\"collection-review\",\"type\":\"" + type +
            "\",\"url\":\"https://www.youtube.com/watch?v=abcdefghijk&list=RDabcdefghijk\",\"reviewCollection\":" + value + "}";
        Assert.Equal(valid, BridgeProtocol.TryParse(json, out var request, out _));
        if (valid) Assert.Equal(value == "true", request!.ReviewCollection);
    }

    [Fact]
    public async Task Raw_body_frame_preserves_wire_bytes_and_validates_without_desktop_payload()
    {
        byte[] bytes = new byte[512 * 1024];
        new Random(17).NextBytes(bytes);
        string json = JsonSerializer.Serialize(new
        {
            v = BridgeProtocol.Version, id = "raw-body-1", type = "browser-body",
            operation = "append", transferId = "raw-transfer-1", session = true,
            offset = 0, chunk = Convert.ToBase64String(bytes), digest = new string('a', 64)
        });
        using var wire = new MemoryStream();
        await BridgeProtocol.WriteFrameAsync(wire, json, CancellationToken.None);
        byte[] expected = wire.ToArray();
        using var fragmented = new FragmentedStream(expected);
        using var frame = Assert.IsType<BridgeUtf8Frame>(await BridgeUtf8Frame.ReadAsync(fragmented, CancellationToken.None));
        Assert.True(BridgeProtocol.TryParseRelay(frame.Json, out var relay, out _));
        Assert.Null(relay.BrowserBody!.Bytes);
        Assert.True(BridgeProtocol.TryParse(frame.Json, out var desktop, out _));
        Assert.Equal(bytes, desktop.BrowserBody!.Bytes);
        using var output = new MemoryStream();
        await frame.WriteAsync(output, CancellationToken.None);
        Assert.Equal(expected, output.ToArray());
        frame.Dispose();
        Assert.Throws<ObjectDisposedException>(() => frame.Json);
        Assert.Equal(bytes, desktop.BrowserBody.Bytes);
        Assert.Null(await BridgeUtf8Frame.ReadAsync(fragmented, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2147483647)]
    public async Task Invalid_length_is_rejected_before_body_read(int length)
    {
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        using var wire = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => BridgeUtf8Frame.ReadAsync(wire, CancellationToken.None));
        Assert.Equal(4, wire.Position);
    }

    [Fact]
    public async Task Truncation_and_invalid_utf8_fail_closed()
    {
        foreach (byte[] bytes in new byte[][] {
            [1, 0], [4, 0, 0, 0, (byte)'{'], [2, 0, 0, 0, 0xc0, 0xaf]
        })
        {
            using var wire = new FragmentedStream(bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => BridgeUtf8Frame.ReadAsync(wire, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Cancelled_body_read_does_not_return_an_incomplete_frame()
    {
        using var wire = new CancelBodyStream();
        using var cancel = new CancellationTokenSource();
        Task<BridgeUtf8Frame?> read = BridgeUtf8Frame.ReadAsync(wire, cancel.Token);
        await wire.BodyEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
    }

    private sealed class FragmentedStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, 4093)], ct);
    }

    private sealed class CancelBodyStream : MemoryStream
    {
        private bool _header;
        internal TaskCompletionSource BodyEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_header)
            {
                _header = true;
                BinaryPrimitives.WriteInt32LittleEndian(buffer.Span, 1024);
                return 4;
            }
            if (buffer.IsEmpty) return 0;
            BodyEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
    }
}
