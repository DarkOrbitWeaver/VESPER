using Vesper.Engine;

namespace Vesper.Tests;

public sealed class MediaBodyReaderTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65537)]
    [InlineData(2097152)]
    public async Task Exact_length_body_is_returned_byte_for_byte(int length)
    {
        byte[] bytes = Payloads.Make(length, 17);
        using var body = new MemoryStream(bytes);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        byte[] result = await MediaBodyReader.ReadKnownAsync(body, length, stall, TimeSpan.FromSeconds(5), default, "short");
        Assert.Equal(bytes, result);
        Assert.Equal(length, body.Position);
    }

    [Theory]
    [InlineData(100, 99)]
    [InlineData(100, 101)]
    [InlineData(0, 1)]
    public async Task Incorrect_length_never_returns_partial_or_truncated_data(int declared, int actual)
    {
        using var body = new MemoryStream(new byte[actual]);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TransientNetworkException>(() => MediaBodyReader.ReadKnownAsync(body,
            declared, stall, TimeSpan.FromSeconds(5), default, "short"));
    }

    [Fact]
    public async Task Oversized_known_range_uses_the_callers_existing_failure_classification()
    {
        using var body = new MemoryStream(new byte[101]);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = new InvalidDataException("oversized range");
        var caught = await Assert.ThrowsAsync<InvalidDataException>(() => MediaBodyReader.ReadKnownAsync(body,
            100, stall, TimeSpan.FromSeconds(5), default, "short", oversizedError: () => error));
        Assert.Same(error, caught);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(65535, 65536)]
    [InlineData(65536, 65536)]
    [InlineData(65536, 65537)]
    [InlineData(65537, 65537)]
    [InlineData(131079, 200000)]
    [InlineData(8388621, 10000000)]
    public async Task Unknown_length_reads_preserve_exact_bytes_and_never_return_padding(int length, int limit)
    {
        byte[] expected = Payloads.Make(length, 531);
        using var body = new MemoryStream(expected);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        byte[] actual = await MediaBodyReader.ReadUnknownAsync(body, limit, stall, TimeSpan.FromSeconds(10),
            default, () => new InvalidDataException("oversized"));
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(65539)]
    public async Task Unknown_length_limit_requires_eof(int limit)
    {
        using var body = new MemoryStream(new byte[limit + 1]);
        using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = new InvalidDataException("oversized");
        Assert.Same(error, await Assert.ThrowsAsync<InvalidDataException>(() =>
            MediaBodyReader.ReadUnknownAsync(body, limit, stall, TimeSpan.FromSeconds(5), default, () => error)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spilled_media_is_exact_or_rejected_and_never_leaves_a_temp_file(bool oversized)
    {
        string root = Directory.CreateTempSubdirectory("vesper-spill-reader-").FullName;
        try
        {
            const int limit = 6 * 1024 * 1024;
            byte[] expected = Payloads.Make(oversized ? limit + 1 : limit - 13, 17);
            using var body = new MemoryStream(expected);
            using var stall = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<byte[]> pending = MediaBodyReader.ReadUnknownAsync(body, limit, stall, TimeSpan.FromSeconds(10),
                default, () => new InvalidDataException("oversized"), spoolDirectory: root);
            if (oversized) await Assert.ThrowsAsync<InvalidDataException>(() => pending);
            else Assert.Equal(expected, await pending);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Cancellation_after_spill_closes_and_removes_the_temporary_file()
    {
        string root = Directory.CreateTempSubdirectory("vesper-spill-cancel-").FullName;
        try
        {
            using var cancel = new CancellationTokenSource();
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            bool observedSpill = false;
            using var body = new ObservedMemoryStream(new byte[8 * 1024 * 1024], offset =>
            {
                if (offset < 5 * 1024 * 1024 || cancel.IsCancellationRequested) return;
                observedSpill = Directory.GetFileSystemEntries(root).Length == 1;
                cancel.Cancel();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaBodyReader.ReadUnknownAsync(body,
                8 * 1024 * 1024, stall, TimeSpan.FromSeconds(10), cancel.Token,
                () => new InvalidDataException(), spoolDirectory: root));
            Assert.True(observedSpill);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ObservedMemoryStream(byte[] data, Action<long> observe) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = Read(buffer.Span);
            observe(Position);
            return ValueTask.FromResult(read);
        }
    }

    [Fact]
    public async Task Unknown_length_cancellation_does_not_return_buffer()
    {
        using var body = new MemoryStream(new byte[65537]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaBodyReader.ReadUnknownAsync(body,
            131072, stall, TimeSpan.FromSeconds(5), cancelled.Token, () => new InvalidDataException()));
    }

    [Fact]
    public async Task Cancellation_prevents_returning_a_buffer()
    {
        using var body = new MemoryStream(new byte[32]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MediaBodyReader.ReadKnownAsync(body,
            32, stall, TimeSpan.FromSeconds(5), cancelled.Token, "short"));
    }
}
