using System.Threading.Channels;

namespace Vesper.Engine;

/// <summary>
/// Experimental, bounded checkpoint lanes. A flush request owns its live
/// partial until the flush acknowledgement; a commit request is accepted
/// only after that acknowledgement. The session keeps its checkpoint lock
/// until the durable commit and pending-extent retirement are acknowledged.
/// </summary>
internal sealed class CheckpointCoordinator : IDisposable
{
    internal const int Capacity = 64;
    internal sealed record CommitRequest(DownloadJob Job, ExtentSet Next, Action Retire)
    {
        internal TaskCompletionSource<DownloadJob> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record FlushRequest(Guid JobId, PartialFile File)
    {
        internal TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Channel<FlushRequest> _flush = Create<FlushRequest>(singleReader: false);
    private readonly Channel<CommitRequest> _commit = Create<CommitRequest>(singleReader: true);
    private readonly object _workerGate = new();
    private Task[]? _workers;
    private bool _disposed;
    internal bool WorkersStarted { get { lock (_workerGate) return _workers is not null; } }
    private readonly Action<IReadOnlyList<CommitRequest>> _commitBatch;
    private long _groups, _groupedRows;
    internal (long Groups, long Rows) GroupUsage => (Interlocked.Read(ref _groups), Interlocked.Read(ref _groupedRows));
    internal void RecordGroup(int count)
    {
        Interlocked.Increment(ref _groups);
        Interlocked.Add(ref _groupedRows, count);
    }

    internal CheckpointCoordinator(Action<IReadOnlyList<CommitRequest>> commitBatch)
    {
        _commitBatch = commitBatch;
    }

    private void EnsureWorkers()
    {
        lock (_workerGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Waiting for a channel must not pin a dedicated thread for the
            // rest of the engine lifetime. The bounded lanes run only when
            // work arrives; synchronous disk I/O stays off network callers.
            if (_workers is null)
            {
                Task[] Start() => [Task.Run(FlushLoopAsync), Task.Run(FlushLoopAsync), Task.Run(CommitLoopAsync)];
                if (ExecutionContext.IsFlowSuppressed()) _workers = Start();
                else
                {
                    using (ExecutionContext.SuppressFlow()) _workers = Start();
                }
            }
        }
    }

    private static Channel<T> Create<T>(bool singleReader) => Channel.CreateBounded<T>(
        new BoundedChannelOptions(Capacity)
        {
            SingleReader = singleReader,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });

    internal async Task FlushAsync(Guid jobId, PartialFile file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureWorkers();
        var request = new FlushRequest(jobId, file);
        await _flush.Writer.WriteAsync(request, ct).ConfigureAwait(false);
        // Once enqueued, cancellation must not release the partial until the
        // actual disk operation has finished.
        await request.Completion.Task.ConfigureAwait(false);
    }

    internal async Task<DownloadJob> CommitAsync(DownloadJob job, ExtentSet next, Action retire)
    {
        EnsureWorkers();
        var request = new CommitRequest(job, next, retire);
        // Already flushed: preserve the existing no-cancellation commit
        // contract. The caller must await this before closing its handle.
        await _commit.Writer.WriteAsync(request).ConfigureAwait(false);
        return await request.Completion.Task.ConfigureAwait(false);
    }

    private async Task FlushLoopAsync()
    {
        while (await _flush.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            if (!_flush.Reader.TryRead(out FlushRequest? request)) continue;
            try
            {
                using (ProcessingTiming.Measure(request.JobId, ProcessingPhase.DiskFlush))
                    request.File.Flush();
                request.Completion.TrySetResult();
            }
            catch (Exception ex) { request.Completion.TrySetException(ex); }
        }
    }

    private async Task CommitLoopAsync()
    {
        var batch = new List<CommitRequest>(Capacity);
        while (await _commit.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (batch.Count < Capacity && _commit.Reader.TryRead(out CommitRequest? request))
                batch.Add(request);
            if (batch.Count == 0) continue;
            try { _commitBatch(batch); }
            catch (Exception ex)
            {
                foreach (CommitRequest item in batch) item.Completion.TrySetException(ex);
            }
            finally { batch.Clear(); }
        }
    }

    // Engine disposal drains every runner first. Closing the channels here
    // wakes idle lane threads; no I/O is abandoned or acknowledged early.
    public void Dispose()
    {
        Task[]? workers;
        lock (_workerGate)
        {
            _disposed = true;
            workers = _workers;
            _flush.Writer.TryComplete();
            _commit.Writer.TryComplete();
        }
        if (workers is not null) Task.WhenAll(workers).GetAwaiter().GetResult();
    }
}