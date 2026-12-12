namespace Vesper.Engine;

/// <summary>Assigns disjoint, bounded, sequentially claimed ranges without retaining a chunk list.</summary>
internal sealed class BoundedRangeQueue(long start, long total)
{
    internal const long MiB = 1024 * 1024;
    internal const long InitialBytes = 2 * MiB;
    private readonly object _gate = new();
    private long _next = start;

    // Header delay and body transfer time are separate: preallocation and
    // metadata persistence must not masquerade as a slow remote link.
    internal static bool PreferLegacyRamp(long sampledBytes, TimeSpan bodyElapsed, TimeSpan headers, long remaining)
        => sampledBytes >= InitialBytes && remaining >= 16 * MiB
            && headers >= TimeSpan.Zero && headers <= TimeSpan.FromMilliseconds(100)
            && bodyElapsed > TimeSpan.Zero
            && sampledBytes / bodyElapsed.TotalSeconds >= 32 * MiB;

    internal static int InitialWorkers(long remaining, int limit)
        => Math.Clamp(remaining >= 16 * MiB ? 4 : remaining >= 4 * MiB ? 2 : 1, 1, Math.Max(1, limit));

    internal bool TryClaim(double rate, int activeWorkers, out ByteRange range)
    {
        lock (_gate)
        {
            long remaining = total - _next;
            if (remaining <= 0) { range = default; return false; }
            int workers = Math.Max(1, activeWorkers);
            // Do not repeatedly divide the tail by workers that have already
            // exited. A lone worker drains larger bounded requests.
            long minimum = Math.Clamp(remaining / (workers * 2L), 4 * MiB, 32 * MiB);
            long desired = double.IsFinite(rate) && rate > 0
                ? (long)Math.Clamp(rate, minimum, 32 * MiB) : minimum;
            long tail = Math.Max(4 * MiB, remaining / workers);
            long count = workers == 1 ? Math.Min(remaining, 32 * MiB)
                : Math.Min(remaining, Math.Min(desired, tail));
            if (remaining <= 32 * MiB && remaining - count < 4 * MiB) count = remaining;
            range = new ByteRange(_next, _next + count);
            _next += count;
            return true;
        }
    }

    internal static int BatchSize(double rate, long activeBytes)
    {
        if (activeBytes >= 32 * MiB) return 256 * 1024;
        if (rate >= 128 * MiB) return 2 * 1024 * 1024;
        if (rate >= 64 * MiB) return 1024 * 1024;
        if (rate >= 16 * MiB) return 512 * 1024;
        return 256 * 1024;
    }
}
