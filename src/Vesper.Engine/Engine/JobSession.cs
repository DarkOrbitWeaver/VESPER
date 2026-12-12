using System.Diagnostics;

namespace Vesper.Engine;

/// <summary>
/// Runtime state of one running job, and the single place where received bytes become durable.
///
/// Checkpoint order (never reordered):
///   1. a chunk is written to the partial file, THEN reported as "pending";
///   2. the partial file is flushed to stable storage;
///   3. the database commit records the extents (this is the durability point);
///   4. only afterwards is the in-memory committed state advanced and the recovery manifest rewritten.
/// A byte is therefore never counted as committed unless it was already on disk when the commit happened.
/// </summary>
internal sealed class JobSession : IDisposable
{
    private readonly DownloadEngine _engine;
    private readonly ExtentSet _pending = new();
    private readonly SemaphoreSlim _checkpointLock = new(1, 1);
    private string? _pendingMediaState;
    private long _writtenSinceCheckpoint;
    private long _lastCheckpointTicks = Stopwatch.GetTimestamp();
    private long _lastManifestTicks;
    private long _manifestGeneration = -1;
    private bool _manifestAttempted;
    private bool _checkpointed;
    private long _runBytes;
    private int _connections;
    private Task? _disposalCancellation;

    // Throughput and ETA are sampled together by the progress pump.
    internal TransferEstimate Estimate { get; } = new();

    public DownloadJob Job { get; }
    public CancellationTokenSource Cts { get; } = new();
    public RateLimiter Limiter { get; } = new();
    public object Gate { get; } = new();
    public PartialFile? File { get; private set; }
    public volatile StopIntent Intent;
    public long CommittedAtStart { get; }
    public Task? RunTask { get; set; }
    internal TaskCompletionSource? BrowserApproval { get; }
    public string Host { get; }

    public JobSession(DownloadEngine engine, DownloadJob job)
    {
        _engine = engine;
        Job = job;
        CommittedAtStart = job.Extents.TotalBytes;
        if (job.BrowserProof is { AwaitingConfirmation: true })
            BrowserApproval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Host = Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out Uri? uri) ? uri.Host.ToLowerInvariant() : "";
        Limiter.SetRate(job.SpeedLimitBytes);
    }

    public int Connections => Volatile.Read(ref _connections);
    public void AddConnection() => Interlocked.Increment(ref _connections);
    public void RemoveConnection() => Interlocked.Decrement(ref _connections);
    public long RunBytes => Interlocked.Read(ref _runBytes);
    public double SpeedBytesPerSecond => Estimate.Rate;

    public long PendingBytes { get { lock (Gate) return _pending.TotalBytes; } }

    public PartialFile OpenFile(bool create = true)
    {
        if (File is not null) return File;
        if (!OperatingSystem.IsWindows()) return File = PartialFile.Open(Job.PartialPath, create);
        if (!create || Job.PartialIdentity is not null || !Job.Extents.IsEmpty)
            return File = PartialFile.OpenOwned(Job);

        PartialFile created = PartialFile.Open(Job.PartialPath, FileMode.CreateNew, allowDelete: true);
        string? identity;
        try
        {
            identity = created.CaptureIdentity();
        }
        catch (Exception ex)
        {
            string? cleanupError = DeleteUnclaimedFile(created);
            if (cleanupError is not null)
                throw CleanupFailure(ex, cleanupError);
            throw;
        }

        try
        {
            if (identity is null)
                throw new LocalStorageException("The new partial has no stable file identity.", new IOException("Missing file identity."));
            _engine.SavePartialIdentity(Job, identity);
            created.MarkIdentitySaved();
            return File = created;
        }
        catch (LocalStorageException ex)
        {
            string? cleanupError = DeleteUnclaimedFile(created);
            if (cleanupError is not null)
                throw CleanupFailure(ex, cleanupError);
            throw;
        }
        catch
        {
            // A non-storage exception may occur after SQLite accepted the identity. Keep the
            // file rather than risk deleting a path that durable state may now own.
            if (identity is not null && Job.PartialIdentity == identity)
            {
                created.MarkIdentitySaved();
                File = created;
            }
            else created.Dispose();
            throw;
        }
    }

    private string? DeleteUnclaimedFile(PartialFile file)
    {
        try
        {
            file.DeleteUnclaimedNewFile();
            return null;
        }
        catch (Exception ex)
        {
            _engine.Log(Job.Id, "partial-cleanup-failed", ex.Message);
            return ex.Message;
        }
        finally { file.Dispose(); }
    }

    private static LocalStorageException CleanupFailure(Exception failure, string cleanupError)
    {
        Exception cause = failure is LocalStorageException storage
            ? storage.InnerException ?? failure
            : failure;
        return new LocalStorageException(failure.Message
            + " The unclaimed partial could not be removed safely; move it to another folder before retrying. "
            + cleanupError, cause);
    }

    public void CloseFile()
    {
        File?.Dispose();
        File = null;
    }

    /// <summary>Writes a chunk; with <paramref name="report"/> it also becomes eligible for the next checkpoint.</summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, long offset, bool report, CancellationToken ct)
    {
        await File!.WriteAsync(data, offset, ct).ConfigureAwait(false);
        Interlocked.Add(ref _runBytes, data.Length);
        _engine.Failpoint("write.afterWrite");
        if (report) Report(new ByteRange(offset, offset + data.Length));

        if (report && CheckpointDue())
            await CheckpointAsync(force: false, ct).ConfigureAwait(false);
    }

    public void SetPhase(JobState state) => _engine.SetPhase(Job, state);

    public async ValueTask MaybeCheckpointAsync(CancellationToken ct)
    {
        if (CheckpointDue())
            await CheckpointAsync(force: false, ct).ConfigureAwait(false);
    }

    internal const long CoalescingByteCeiling = 128L * 1024 * 1024;

    private bool CoalescingEligible => _engine.Options.EnableBoundedCheckpointCoalescing
        && _engine.Options.CheckpointBytes == 4L * 1024 * 1024
        && _engine.Options.CheckpointInterval == TimeSpan.FromSeconds(2)
        && Job.Kind == JobKind.Http && Job.Identity == IdentityLevel.StrongEtag
        && Job.AcceptsRanges && !Job.NonResumable && Job.PieceMapJson is null
        && Job.BrowserProof is null && Job.MediaProvider is null && Job.MediaPlanJson is null
        && Job.Output == MediaOutput.Original;

    internal bool CheckpointDue() => IsCheckpointDue(
        Volatile.Read(ref _writtenSinceCheckpoint),
        Stopwatch.GetElapsedTime(Volatile.Read(ref _lastCheckpointTicks)),
        _engine.Options.CheckpointBytes, _engine.Options.CheckpointInterval,
        SpeedBytesPerSecond, CoalescingEligible);

    // Independent rate estimate, not pendingBytes/elapsed. In the experimental
    // path the initial grace is bounded by both time and a byte trigger.
    // These are write-boundary triggers, not a guarantee against in-flight writes
    // or a stalled storage device. Custom settings keep the existing policy.
    internal static bool IsCheckpointDue(long pending, TimeSpan elapsed, long byteLimit,
        TimeSpan interval, double sampledRate, bool coalesce)
    {
        if (pending <= 0) return false;
        if (elapsed >= interval) return true;
        long threshold = Math.Max(byteLimit, (long)(sampledRate * 4));
        if (coalesce)
        {
            if (pending >= CoalescingByteCeiling) return true;
            if (elapsed < TimeSpan.FromMilliseconds(500)) return false;
            threshold = Math.Min(threshold, CoalescingByteCeiling);
        }
        return pending >= threshold;
    }

    /// <summary>Marks a fully WRITTEN, already validated range as pending durability.</summary>
    public void Report(ByteRange range, string? mediaState = null)
    {
        lock (Gate)
        {
            _pending.AddOwned(range);
            Volatile.Write(ref _writtenSinceCheckpoint, _pending.TotalBytes);
            if (mediaState is not null) _pendingMediaState = mediaState;
        }
    }

    internal void SavePendingMediaState(string mediaState)
    {
        lock (Gate)
        {
            if (!_pending.IsEmpty) _pendingMediaState = mediaState;
        }
    }

    public async Task CheckpointAsync(bool force, CancellationToken ct = default)
    {
        if (force || CoalescingEligible && Volatile.Read(ref _writtenSinceCheckpoint) >= CoalescingByteCeiling)
            await _checkpointLock.WaitAsync(ct).ConfigureAwait(false);
        else if (!await _checkpointLock.WaitAsync(0, ct).ConfigureAwait(false)) return;   // someone else is already doing it
        try
        {
            ByteRange[] batch;
            string? media;
            lock (Gate)
            {
                if (_pending.IsEmpty)
                {
                    Volatile.Write(ref _writtenSinceCheckpoint, 0);
                    batch = [];
                    media = null;
                }
                else
                {
                    // A competing worker may have retired the batch after our first due check.
                    if (!force && Job.Kind == JobKind.Http && !CheckpointDue()) return;
                    batch = [.. _pending.Ranges];
                    media = _pendingMediaState;
                }
            }

            if (batch.Length == 0)
            {
                // A mid-transfer checkpoint may already have retired the final bytes
                // without refreshing the throttled sidecar. A forced HTTP checkpoint
                // must retain the latest recovery proof even when no new flush is needed.
                if (force && _checkpointed && File is not null
                    && _engine.CaptureHttpManifestSnapshot(Job, _manifestGeneration) is { } saved)
                    WriteRecoveryManifest(saved);
                return;
            }

            _engine.Failpoint("checkpoint.beforeFlush");
            // Grouping is qualified only for ordinary HTTP. Media checkpoints
            // keep their original path; explicit grouped crash tests use this lane.
            CheckpointCoordinator? coordinator = Job.Kind == JobKind.Http && media is null
                && Job.MediaPlanJson is null && Job.MediaProvider is null && Job.BrowserProof is null
                && Job.Output == MediaOutput.Original && Job.PieceMapJson is null ? _engine.Checkpoints : null;
            if (coordinator is not null)
                await coordinator.FlushAsync(Job.Id, File!, ct).ConfigureAwait(false);
            else
            {
                SemaphoreSlim? gate = _engine.CheckpointFlushGate;
                if (gate is not null) await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    using (ProcessingTiming.Measure(Job.Id, ProcessingPhase.DiskFlush)) File!.Flush();
                }
                finally { gate?.Release(); }
            }
            _engine.Failpoint("checkpoint.afterFlush");

            ExtentSet next = Job.Extents.Clone();
            foreach (ByteRange r in batch) next.Add(r);
            void RetirePending()
            {
                lock (Gate)
                {
                    foreach (ByteRange r in batch) _pending.Remove(r);
                    Volatile.Write(ref _writtenSinceCheckpoint, _pending.TotalBytes);
                    Volatile.Write(ref _lastCheckpointTicks, Stopwatch.GetTimestamp());
                    if (_pending.IsEmpty) _pendingMediaState = null;
                }
            }
            DownloadJob committed = coordinator is null
                ? _engine.CommitCheckpoint(Job, next, media, RetirePending)
                : await coordinator.CommitAsync(Job, next, RetirePending).ConfigureAwait(false);
            Debug.Assert(Job.Extents.Ranges.SequenceEqual(committed.Extents.Ranges),
                "The live job must match the extent set saved by this checkpoint.");
            _engine.Failpoint("checkpoint.afterCommit");
            // The manifest is a temp-file write plus a rename, which sync folders and antivirus notice.
            // The database commit above is the real checkpoint; the manifest only needs to be recent.
            _checkpointed = true;
            if (force || !_manifestAttempted || Stopwatch.GetElapsedTime(_lastManifestTicks) >= TimeSpan.FromSeconds(10))
                WriteRecoveryManifest(committed);
        }
        finally
        {
            _checkpointLock.Release();
        }
    }

    private void WriteRecoveryManifest(DownloadJob committed)
    {
        _manifestAttempted = true;
        _lastManifestTicks = Stopwatch.GetTimestamp();
        if (_engine.WriteManifest(committed, File?.Handle))
            _manifestGeneration = committed.Generation;
    }

    public void Sample()
    {
        if (Job.State != JobState.Downloading) { Estimate.Reset(); return; }
        long progress;
        lock (Gate) progress = Job.Extents.TotalBytes + _pending.TotalBytes;
        Estimate.Sample(Stopwatch.GetTimestamp(), progress, Job.TotalBytes);
    }

    // Called while the engine still owns this session under its lock. CancelAsync
    // publishes cancellation immediately but dispatches registered callbacks off
    // that lock. The session cannot be removed/disposed until the lock is released.
    internal Task BeginDisposalCancellation() => _disposalCancellation ??= Cts.CancelAsync();

    public void Dispose()
    {
        CloseFile();
        _checkpointLock.Dispose();
        if (_disposalCancellation is not { IsCompleted: false } pending)
        {
            _ = _disposalCancellation?.Exception;
            Cts.Dispose();
        }
        else
        {
            // Cancellation callbacks may still be unwinding even after the runner
            // exits. CTS.Dispose is not safe concurrently with that operation.
            _ = pending.ContinueWith(completed =>
            {
                _ = completed.Exception;
                Cts.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
