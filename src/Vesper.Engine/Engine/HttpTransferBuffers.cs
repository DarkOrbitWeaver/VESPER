namespace Vesper.Engine;

/// <summary>
/// Bounds active HTTP transfer arrays across all concurrent jobs and retains
/// only a small, engine-owned cache. Does not bound transport internals or
/// process working set. Exact arrays make the reservation equal to capacity.
/// </summary>
internal sealed class HttpTransferBuffers(long maxBytes = HttpTransferBuffers.DefaultMaxBytes)
{
    internal const long DefaultMaxBytes = 48L * 1024 * 1024;
    internal const int BaseSize = 128 * 1024;
    internal const long MaxCachedBytes = 1024 * 1024;
    internal const long IdleCachedBytes = 2L * BaseSize;
    private readonly SegmentBufferLimiter _budget = new(maxSlots: int.MaxValue, maxBytes: maxBytes);
    private readonly object _cacheGate = new();
    private readonly Stack<byte[]>?[] _cache = new Stack<byte[]>?[5];
    private long _cachedBytes;

    internal long ActiveBytes => _budget.ActiveBytes;
    internal long PeakActiveBytes => _budget.PeakBytes;
    internal long CachedBytes { get { lock (_cacheGate) return _cachedBytes; } }

    internal async ValueTask<Lease> RentAsync(int size, bool second, CancellationToken ct)
    {
        if (size < BaseSize || size > 2 * 1024 * 1024 || (size & (size - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(size));
        // Reserve both arrays together. A replay or double-buffered worker
        // must never hold one budget slot while waiting for the other.
        SegmentBufferLease reservation = await _budget.AcquireAsync((long)size * (second ? 2 : 1), ct).ConfigureAwait(false);
        byte[]? first = null, other = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            first = RentExact(size);
            if (second) other = RentExact(size);
            return new Lease(this, reservation, first, other);
        }
        catch
        {
            Return(first);
            Return(other);
            reservation.Dispose();
            TrimIdle();
            throw;
        }
    }

    private static int Bucket(int size) => System.Numerics.BitOperations.Log2((uint)(size / BaseSize));

    private byte[] RentExact(int size)
    {
        lock (_cacheGate)
        {
            if (_cache[Bucket(size)] is { Count: > 0 } bucket)
            {
                _cachedBytes -= size;
                return bucket.Pop();
            }
        }
        return new byte[size];
    }

    private void Return(byte[]? array)
    {
        if (array is null) return;
        lock (_cacheGate)
        {
            // No thread-local or process-wide retention. A burst of workers
            // cannot permanently leave a large population of arrays behind.
            if (array.Length > MaxCachedBytes - _cachedBytes) return;
            (_cache[Bucket(array.Length)] ??= new Stack<byte[]>()).Push(array);
            _cachedBytes += array.Length;
        }
    }

    private void TrimIdle()
    {
        lock (_cacheGate)
        {
            if (_budget.ActiveBytes != 0) return;
            for (int i = _cache.Length - 1; i >= 0; i--)
            {
                if (_cache[i] is not { } bucket) continue;
                while (bucket.Count > 0 && (i > 0 || _cachedBytes > IdleCachedBytes))
                    _cachedBytes -= bucket.Pop().Length;
            }
        }
    }

    internal sealed class Lease(HttpTransferBuffers owner, SegmentBufferLease reservation, byte[] first, byte[]? second) : IDisposable
    {
        private SegmentBufferLease? _reservation = reservation;
        private byte[]? _first = first;
        private byte[]? _second = second;
        internal byte[] First => _first ?? throw new ObjectDisposedException(nameof(Lease));
        internal byte[]? Second => _second;

        public void Dispose()
        {
            SegmentBufferLease? owned = Interlocked.Exchange(ref _reservation, null);
            if (owned is null) return;
            try
            {
                owner.Return(Interlocked.Exchange(ref _first, null));
                owner.Return(Interlocked.Exchange(ref _second, null));
            }
            finally
            {
                owned.Dispose();
                owner.TrimIdle();
            }
        }
    }
}
