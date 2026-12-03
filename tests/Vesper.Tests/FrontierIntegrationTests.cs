using System.Security.Cryptography;
using Vesper.Engine;

namespace Vesper.Tests;

public sealed class FrontierIntegrationTests
{
    [Theory]
    [InlineData(false, 65536)]
    [InlineData(true, 65536)]
    [InlineData(true, 17)]
    [InlineData(true, 15)]
    public async Task StreamingTransportSegmentsPreserveBytesAcrossReadAndCipherBoundaries(bool encrypted, int maxRead)
    {
        byte[] clear = FaultServer.HlsExpected();
        using var aes = Aes.Create();
        aes.Key = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        aes.IV = new byte[16];
        byte[] wire = encrypted ? aes.EncryptCbc(clear, aes.IV, PaddingMode.PKCS7) : clear;
        using var input = new ShortReads(wire, maxRead);
        using var output = new MemoryStream();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var validator = new TransportStreamValidator();
        long count = await HlsTransfer.StreamTransportStreamAsync(input, validator, hash,
            async (bytes, offset, ct) =>
            {
                Assert.Equal(output.Length, offset);
                hash.AppendData(bytes.Span);
                await output.WriteAsync(bytes, ct);
            }, wire.Length, wire.Length, encrypted ? aes.Key : null, encrypted ? aes.IV : null,
            null, TimeSpan.FromSeconds(10), null, null, default);
        validator.Finish(requireAudio: true, requireVideo: true);
        Assert.Equal(clear.Length, count);
        Assert.Equal(clear, output.ToArray());
        Assert.Equal(SHA256.HashData(clear), hash.GetHashAndReset());
    }

    [Fact]
    public async Task StreamingTransportRejectsTruncatedResponseAndInvalidPacket()
    {
        byte[] bytes = FaultServer.HlsSegment(0);
        foreach (bool corrupted in new[] {false, true})
        {
            byte[] wire = bytes.ToArray();
            if (corrupted) wire[0] = 0;
            using var stream = new MemoryStream(wire);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var ex = await Record.ExceptionAsync(() => HlsTransfer.StreamTransportStreamAsync(stream,
                new TransportStreamValidator(), hash, (_, _, _) => ValueTask.CompletedTask,
                corrupted ? wire.Length : wire.Length + 188L, wire.Length + 188L,
                null, null, null, TimeSpan.FromSeconds(10), null, null, default));
            Assert.IsType(corrupted ? typeof(MediaContainerException) : typeof(TransientNetworkException), ex);
        }
    }

    [Fact]
    public async Task PublicationCopyHashesExactlyTheBytesItWrites()
    {
        byte[] bytes = Payloads.Make(1024 * 1024 + 127, 23);
        using var source = new ShortReads(bytes, 4093);
        using var destination = new MemoryStream();
        string digest = await DownloadEngine.CopyAndHashAsync(source, destination, default);
        Assert.Equal(bytes, destination.ToArray());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), digest);
    }

    [Theory]
    [InlineData(1000, 1, 1)]
    [InlineData(1000, 32, 1)]
    [InlineData(1000, 1, 32)]
    [InlineData(1000000, 3, 5)]
    public void ActiveSubsystemsShareOnePositiveConfiguredCeiling(long rate, int http, int torrents)
    {
        var budget = BandwidthBudget.Allocate(rate, http, torrents);
        Assert.True(budget.HttpBytesPerSecond > 0);
        Assert.True(budget.TorrentDownloadBytesPerSecond > 0);
        Assert.Equal(rate, budget.HttpBytesPerSecond + budget.TorrentDownloadBytesPerSecond);
    }

    private sealed class ShortReads(byte[] bytes, int maxRead) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, maxRead)], ct);
    }
}