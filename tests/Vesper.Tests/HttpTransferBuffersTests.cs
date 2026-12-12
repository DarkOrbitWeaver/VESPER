using Vesper.Engine;

namespace Vesper.Tests;

public sealed class HttpTransferBuffersTests
{
    [Fact]
    public async Task Budget_bounds_actual_active_arrays_and_reserves_pairs_atomically()
    {
        const int size = HttpTransferBuffers.BaseSize;
        var pool = new HttpTransferBuffers(3L * size);
        using var first = await pool.RentAsync(size, second: false, CancellationToken.None);
        using var pair = await pool.RentAsync(size, second: true, CancellationToken.None);
        Assert.Equal(3L * size, pool.ActiveBytes);
        Assert.Equal(size, first.First.Length);
        Assert.Null(first.Second);
        Assert.Equal(size, pair.First.Length);
        Assert.Equal(size, pair.Second!.Length);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<HttpTransferBuffers.Lease> waiting = pool.RentAsync(size, second: true, deadline.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        first.Dispose();
        Assert.False(waiting.IsCompleted);
        Assert.Equal(2L * size, pool.ActiveBytes);
        pair.Dispose();
        using var next = await waiting;
        Assert.Equal(2L * size, pool.ActiveBytes);
        next.Dispose();
        next.Dispose();
        Assert.Equal(0, pool.ActiveBytes);
        Assert.Equal(3L * size, pool.PeakActiveBytes);
    }

    [Fact]
    public async Task Cache_retains_only_a_bounded_working_set_and_trims_when_idle()
    {
        const int size = HttpTransferBuffers.BaseSize;
        var pool = new HttpTransferBuffers();
        var leases = new List<HttpTransferBuffers.Lease>();
        for (int i = 0; i < 24; i++)
            leases.Add(await pool.RentAsync(size, false, CancellationToken.None));
        Assert.Equal(24L * size, pool.PeakActiveBytes);
        foreach (var lease in leases)
        {
            lease.Dispose();
            Assert.InRange(pool.CachedBytes, 0, HttpTransferBuffers.MaxCachedBytes);
        }
        Assert.Equal(0, pool.ActiveBytes);
        Assert.Equal(HttpTransferBuffers.IdleCachedBytes, pool.CachedBytes);
        Assert.Throws<ObjectDisposedException>(() => _ = leases[0].First);

        using var first = await pool.RentAsync(size, false, CancellationToken.None);
        byte[] array = first.First;
        first.Dispose();
        using var second = await pool.RentAsync(size, false, CancellationToken.None);
        Assert.Same(array, second.First);
        second.Dispose();
        using var large = await pool.RentAsync(2 * 1024 * 1024, true, CancellationToken.None);
        large.Dispose();
        Assert.Equal(0, pool.ActiveBytes);
        Assert.Equal(HttpTransferBuffers.IdleCachedBytes, pool.CachedBytes);
    }

    [Fact]
    public async Task Cancelled_wait_does_not_consume_or_leak_budget()
    {
        const int size = HttpTransferBuffers.BaseSize;
        var pool = new HttpTransferBuffers(size);
        using var first = await pool.RentAsync(size, second: false, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        Task<HttpTransferBuffers.Lease> waiting = pool.RentAsync(size, second: false, cancel.Token).AsTask();
        Assert.False(waiting.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(size, pool.ActiveBytes);
        first.Dispose();
        using var next = await pool.RentAsync(size, second: false, CancellationToken.None);
        Assert.Equal(size, pool.ActiveBytes);
        next.Dispose();
        Assert.Equal(0, pool.ActiveBytes);
        Assert.Equal(size, pool.PeakActiveBytes);
    }
}
