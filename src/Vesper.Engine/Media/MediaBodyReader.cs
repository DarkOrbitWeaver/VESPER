namespace Vesper.Engine;

// Known-length HTTP bodies can be read directly into their final buffer rather
// than copying every chunk through a scratch array and a MemoryStream.
// Callers must validate the framing, limit and reservation before allocation.
internal static class MediaBodyReader
{
    internal static async Task<byte[]> ReadKnownAsync(Stream body, int length,
        CancellationTokenSource stall, TimeSpan timeout, CancellationToken ct,
        string incompleteMessage, RateLimiter? local = null, RateLimiter? global = null, Func<Exception>? oversizedError = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        byte[] result = GC.AllocateUninitializedArray<byte>(length);
        int offset = 0;
        while (offset < result.Length)
        {
            int read = await body.ReadAsync(result.AsMemory(offset, Math.Min(64 * 1024, result.Length - offset)),
                stall.Token).ConfigureAwait(false);
            if (read == 0) throw new TransientNetworkException(incompleteMessage);
            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            if (local is not null) await local.AcquireAsync(read, ct).ConfigureAwait(false);
            if (global is not null) await global.AcquireAsync(read, ct).ConfigureAwait(false);
            offset += read;
            stall.CancelAfter(timeout);
        }
        // HTTP content framing normally makes this an immediate EOF. A custom
        // or chunked stream must not be able to silently discard excess bytes.
        byte[] extra = new byte[1];
        if (await body.ReadAsync(extra.AsMemory(), stall.Token).ConfigureAwait(false) != 0)
            throw oversizedError?.Invoke() ?? new TransientNetworkException("A media object exceeded its declared size.");
        ct.ThrowIfCancellationRequested();
        return result;
    }

    // Bound the live intermediate storage without doubling every pre-header
    // reservation (which would starve legitimate concurrent media requests).
    // For leased bodies, retain at most 4 MiB in blocks and spool larger
    // unknown-length bodies to a private, delete-on-close temporary file.
    // Small unleased metadata/key requests never touch disk.
    internal static async Task<byte[]> ReadUnknownAsync(Stream body, int limit,
        CancellationTokenSource stall, TimeSpan timeout, CancellationToken ct,
        Func<Exception> oversizedError, RateLimiter? local = null, RateLimiter? global = null,
        string? spoolDirectory = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        const int blockSize = 64 * 1024;
        int memoryLimit = spoolDirectory is null ? limit :
            Math.Min(4 * 1024 * 1024, Math.Max(0, limit / 2 - blockSize));
        var blocks = new List<byte[]>();
        FileStream? spool = null;
        byte[]? scratch = null;
        int total = 0;
        try
        {
            bool eof = false;
            while (total < limit && !eof)
            {
                ct.ThrowIfCancellationRequested();
                int size = Math.Min(blockSize, limit - total);
                byte[] block = spool is null ? GC.AllocateUninitializedArray<byte>(size)
                    : scratch ??= GC.AllocateUninitializedArray<byte>(blockSize);
                int filled = 0;
                while (filled < size)
                {
                    int read = await body.ReadAsync(block.AsMemory(filled, size - filled), stall.Token).ConfigureAwait(false);
                    if (read == 0) { eof = true; break; }
                    stall.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (local is not null) await local.AcquireAsync(read, ct).ConfigureAwait(false);
                    if (global is not null) await global.AcquireAsync(read, ct).ConfigureAwait(false);
                    filled += read;
                    total += read;
                    stall.CancelAfter(timeout);
                }
                if (filled == 0) break;
                if (spool is null && spoolDirectory is not null && total > memoryLimit)
                {
                    stall.CancelAfter(Timeout.InfiniteTimeSpan);
                    try
                    {
                        string path = Path.Combine(spoolDirectory, "media-buffer-" + Guid.NewGuid().ToString("N") + ".tmp");
                        spool = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1,
                            FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                        foreach (byte[] previous in blocks)
                            await spool.WriteAsync(previous, ct).ConfigureAwait(false);
                        blocks.Clear();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new LocalStorageException("Unable to spool a media object: " + ex.Message, ex); }
                    stall.CancelAfter(timeout);
                }
                if (spool is not null)
                {
                    stall.CancelAfter(Timeout.InfiniteTimeSpan);
                    try { await spool.WriteAsync(block.AsMemory(0, filled), ct).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { throw new LocalStorageException("Unable to spool a media object: " + ex.Message, ex); }
                    stall.CancelAfter(timeout);
                }
                else blocks.Add(block);
            }
            if (!eof)
            {
                byte[] extra = new byte[1];
                if (await body.ReadAsync(extra.AsMemory(), stall.Token).ConfigureAwait(false) != 0)
                    throw oversizedError();
            }
            ct.ThrowIfCancellationRequested();
            if (total == 0) return [];
            if (spool is null && blocks.Count == 1 && blocks[0].Length == total) return blocks[0];

            stall.CancelAfter(Timeout.InfiniteTimeSpan);
            scratch = null;
            byte[] result = GC.AllocateUninitializedArray<byte>(total);
            if (spool is not null)
            {
                try
                {
                    spool.Position = 0;
                    await spool.ReadExactlyAsync(result, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new LocalStorageException("Unable to read a spooled media object: " + ex.Message, ex); }
            }
            else
            {
                int offset = 0;
                foreach (byte[] block in blocks)
                {
                    ct.ThrowIfCancellationRequested();
                    int count = Math.Min(block.Length, total - offset);
                    block.AsSpan(0, count).CopyTo(result.AsSpan(offset));
                    offset += count;
                }
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            blocks.Clear();
            if (spool is not null) await spool.DisposeAsync().ConfigureAwait(false);
        }
    }
}
