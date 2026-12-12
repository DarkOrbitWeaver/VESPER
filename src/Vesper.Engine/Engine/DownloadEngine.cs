using System.Collections.Concurrent;
using System.Net.NetworkInformation;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace Vesper.Engine;

/// <summary>
/// The coordinator. It is the only writer of the <see cref="JobStore"/> and the only owner of durable job
/// state; the UI and the browser bridge ask it to do things and receive immutable snapshots back.
/// Locking: <c>_lock</c> guards the job tables and every store write; a session's own gate guards its
/// pending extents. Code holding a session gate never takes <c>_lock</c>.
/// </summary>
public sealed partial class DownloadEngine : IDisposable
{
    public EngineOptions Options { get; }
    internal string PartialsFolder { get; }
    internal RateLimiter GlobalLimiter { get; } = new();
    private readonly SegmentBufferLimiter _segmentBuffers = new();
    internal HttpTransferBuffers HttpBuffers { get; } = new();
    internal SemaphoreSlim? CheckpointFlushGate { get; }
    internal CheckpointCoordinator? Checkpoints { get; }

    private readonly JobStore _store;
    private readonly HttpTransport _http;
    private readonly RetryPolicy _retry;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HashSet<Task> _runningTasks = [];
    private int _activeOperations;
    private TaskCompletionSource? _operationsDrained;
    private readonly Dictionary<Guid, DownloadJob> _jobs = [];
    private readonly MediaDeliveryHistory _mediaDeliveryHistory = new();
    private readonly Dictionary<Guid, JobSession> _sessions = [];
    private readonly Dictionary<string, HostGateEntry> _hostGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, RequestCredentials> _credentials = [];
    private readonly HashSet<Guid> _forced = [];
    private readonly HashSet<Guid> _missing = [];
    private readonly ConcurrentQueue<JobSnapshot> _outbox = new();
    private readonly object _outboxLock = new();
    private readonly Dictionary<Guid, PendingRunOutcome> _pendingRunOutcomes = [];
    private Timer? _wakeTimer;
    private Timer? _pumpTimer;
    private volatile bool _crashed;
    private bool _disposed;
    private bool _wasActive;
    private readonly Dictionary<DuplicateKey, List<DownloadJob>> _duplicateCandidates = [];

    private readonly record struct DuplicateKey(Guid Source, MediaOutput Output);
    private sealed record PendingRunOutcome(DownloadJob Job, DownloadJob Expected, RunOutcome Outcome, bool Progressed,
        DateTime RetryAt, int Failures);

    /// <summary>Raised after any durable or visible change of one job (add, state change, rename…).</summary>
    public event Action<JobSnapshot>? JobChanged;
    public event Action<Guid>? JobRemoved;
    /// <summary>Raised roughly 5 times a second, and only while at least one job is running.</summary>
    public event Action<IReadOnlyList<JobSnapshot>>? Progress;
    /// <summary>True when any job is running. Used for sleep prevention and the tray icon.</summary>
    public event Action<bool>? ActivityChanged;

    private DownloadEngine(EngineOptions options)
    {
        Options = options;
        Directory.CreateDirectory(options.DataDirectory);
        PartialsFolder = PartialFile.PrivateFolder(options.DataDirectory);
        JobStore store = JobStore.Open(Path.Combine(options.DataDirectory, "vesper.db"), options.EnableEnvelopeStorage);
        HttpTransport? http = null;
        try
        {
            http = new HttpTransport(options, options.EnableDevelopmentTrace
                ? (jobId, code, outcome, facts) => RecordDevelopmentStep("http", code, outcome, facts, DiagnosticJson.Default.JsonElement, jobId: jobId) : null);
            _store = store;
            if (options.EnableDevelopmentTrace) store.EnableDevelopmentTrace(options.DiagnosticBuild);
            _http = http;
            _retry = new RetryPolicy(options.Retry);
            if (options.CheckpointFlushParallelism > 0)
                CheckpointFlushGate = new SemaphoreSlim(options.CheckpointFlushParallelism);
            GlobalLimiter.SetRate(options.GlobalLimitBytesPerSecond);
            foreach (DownloadJob job in store.LoadAll(deferHistory: true))
            {
                if (job.Kind == JobKind.BrowserFile)
                {
                    // Older versions imported Chrome completions into VESPER history.
                    // Remove only the database record. The downloaded file remains untouched.
                    store.Delete(job.Id);
                    continue;
                }
                _jobs[job.Id] = job;
                AddDuplicateCandidateLocked(job);
            }
            // Explicit opt-in must exercise the real grouped lane even during
            // crash injection; otherwise qualification silently tests legacy I/O.
            if (options.EnableGroupedCheckpoints && !options.EnableDevelopmentTrace)
                Checkpoints = new CheckpointCoordinator(CommitGroupedHttpCheckpoints);
        }
        catch
        {
            Checkpoints?.Dispose();
            CheckpointFlushGate?.Dispose();
            http?.Dispose();
            store.Dispose();
            throw;
        }
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    /// <summary>Opens the store, reconciles state left by a previous run, and starts what is queued.</summary>
    public static DownloadEngine Start(EngineOptions options)
    {
        var engine = new DownloadEngine(options);
        try
        {
            engine.Recover();
            lock (engine._lock)
                foreach (DownloadJob job in engine._jobs.Values) engine._mediaDeliveryHistory.Observe(job);
            engine.NormalizeQueueOrdersOnStartup();
            engine.MeteredNetworkPreferenceChanged();
            engine.ScheduleNext();
            _ = engine.RefreshAvailabilityAsync();
            return engine;
        }
        catch
        {
            // A recovery write can fail after the constructor has subscribed to network events.
            // Failed startup must not leave SQLite open or a half-started engine subscribed.
            engine.Dispose();
            throw;
        }
    }

    public bool RecoveredFromCorruptDatabase => _store.RecoveredFromCorruption;
    public string? CorruptDatabaseBackup => _store.CorruptBackupPath;

    internal ValueTask<SegmentBufferLease> AcquireSegmentBufferAsync(long bytes, CancellationToken ct) =>
        _segmentBuffers.AcquireAsync(bytes, ct);

    internal (int Slots, long Bytes) MediaBufferUsage => _segmentBuffers.Usage;
    internal long MediaBufferPeakBytes => _segmentBuffers.PeakBytes;

    public int ActiveTransferCount
    {
        get { lock (_lock) return _sessions.Count + (_browserBodies?.ActiveCount ?? 0); }
    }

    public bool HasActiveJobs
    {
        get { lock (_lock) return _jobs.Values.Any(job => JobStates.IsActive(job.State)); }
    }

    public void SetEffectiveGlobalLimit(long bytesPerSecond) =>
        GlobalLimiter.SetRate(Math.Max(0, bytesPerSecond));

    public bool IsScheduleOpenNow() => Options.Schedule.IsOpen(DateTime.Now);

    public bool IsMeteredNetworkBlocked() =>
        Options.PauseOnMeteredNetwork && ReadNetworkCostStatus() != NetworkCostStatus.Unmetered;

    // snapshots

    public IReadOnlyList<JobSnapshot> Snapshots()
    {
        lock (_lock) return [.. _jobs.Values.OrderBy(j => j.QueueOrder).Select(SnapshotLocked)];
    }

    public JobSnapshot? Snapshot(Guid id)
    {
        lock (_lock) return _jobs.TryGetValue(id, out DownloadJob? job) ? SnapshotLocked(job) : null;
    }

    private JobSnapshot SnapshotLocked(DownloadJob job)
    {
        _sessions.TryGetValue(job.Id, out JobSession? session);
        long committed;
        long progress;
        if (session is not null)
        {
            lock (session.Gate)
            {
                committed = job.Extents.TotalBytes;
                progress = committed + session.PendingBytes;
            }
        }
        else
        {
            committed = job.Extents.TotalBytes;
            progress = job.State == JobState.Completed ? job.TotalBytes ?? committed : committed;
        }

        bool downloading = job.State == JobState.Downloading;
        TransferEstimate? estimate = downloading ? session?.Estimate : null;

        return new JobSnapshot
        {
            Id = job.Id, Kind = job.Kind, Output = job.Output, FileName = job.FileName, Destination = job.DestinationFolder,
            SourceUrl = job.DeferredSource is null ? job.SourceUrl : "", DeferredSource = job.DeferredSource,
            OriginalPageUrl = job.OriginalPageUrl, MediaProvider = job.MediaProvider, MediaId = job.MediaId,
            MediaQuality = job.MediaQuality, MediaFormatId = job.MediaFormatId, MediaThumbnailUrl = job.MediaThumbnailUrl, MediaExpiresAt = job.MediaExpiresAt,
            PartialPath = job.PartialPath, FinalPath = job.FinalPath,
            // Completion is durable already, but actions must not race the runner's final cleanup.
            State = job.State == JobState.Completed && session is not null ? JobState.Finalizing : job.State,
            Reason = job.Reason, Message = job.Message,
            IsUnacceptedBrowserCapture = job.BrowserProof is { } proof
                && (proof.AwaitingConfirmation || job.Reason == "browser-fallback"),
            HasNonPortableMediaSelection = job.MediaPlanJson is not null || job.MediaMetadataJson is not null,
            TotalBytes = job.TotalBytes, CommittedBytes = committed, ProgressBytes = progress,
            SpeedBytesPerSecond = downloading && estimate?.WaitingForData != true ? session?.SpeedBytesPerSecond ?? 0 : 0,
            Eta = estimate?.Remaining, EstimatingEta = estimate?.Estimating == true, WaitingForData = estimate?.WaitingForData == true,
            Connections = session?.Connections ?? 0,
            Priority = job.Priority, SpeedLimitBytes = job.SpeedLimitBytes, QueueOrder = job.QueueOrder,
            CreatedUtc = job.CreatedUtc, CompletedUtc = job.CompletedUtc, NextRetryUtc = job.NextRetryUtc, RetryCount = job.RetryCount,
            FileMissing = _missing.Contains(job.Id), Identity = job.Identity, AcceptsRanges = job.AcceptsRanges,
            IsLiveRecording = job.State != JobState.Completed && HlsTransfer.IsLiveState(job.MediaState),
            ContentType = job.ContentType, Category = job.Category, Rescue = job.RescueMode,
            HasExpectedHash = job.ExpectedSha256 is not null, HasPieceMap = job.PieceMapJson is not null, Sha256Verified = job.Sha256Verified
        };
    }

    private void Changed(DownloadJob job)
    {
        _mediaDeliveryHistory.Observe(job);
        _outbox.Enqueue(SnapshotLocked(job));
    }

    /// <summary>Advisory route preference from recent native outcomes; never evidence of media identity.</summary>
    public JobKind? PreferredMediaDelivery(string provider, IReadOnlyCollection<JobKind> available, long? expectedBytes = null, string? pageUrl = null)
    {
        lock (_lock) return _mediaDeliveryHistory.Preferred(provider, available, DateTime.UtcNow, expectedBytes, pageUrl);
    }

    private static bool IsDuplicateCandidate(DownloadJob job) =>
        job.Kind is not (JobKind.BrowserFile or JobKind.BrowserStream) && job.State is not (JobState.Completed or JobState.Cancelled);

    private bool TryGetDuplicateKey(DownloadJob job, out DuplicateKey key)
    {
        if (job.SourceLookup is { Length: 32 } lookup)
        {
            key = new DuplicateKey(new Guid(lookup.AsSpan(0, 16)), job.Output);
            return true;
        }
        if (Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out Uri? uri))
        {
            key = new DuplicateKey(_store.SourceKey(UrlPolicy.Normalize(uri)), job.Output);
            return true;
        }

        key = default;
        return false;
    }

    private bool HasConflictingDownloadLocked(DownloadJob job)
    {
        if (!TryGetDuplicateKey(job, out DuplicateKey key)
            || !_duplicateCandidates.TryGetValue(key, out List<DownloadJob>? candidates)
            || !Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out var source))
            return false;
        var request = new AddRequest(job.SourceUrl, Kind: job.Kind, MediaPlanJson: job.MediaPlanJson, Output: job.Output);
        string normalized = UrlPolicy.Normalize(source);
        return candidates.Any(candidate => candidate.Id != job.Id && IsDuplicateCandidate(candidate)
            && MatchesSource(candidate, normalized) && SameRequestPlan(candidate, request));
    }

    private void AddDuplicateCandidateLocked(DownloadJob job)
    {
        if (!IsDuplicateCandidate(job) || !TryGetDuplicateKey(job, out DuplicateKey key)) return;
        if (!_duplicateCandidates.TryGetValue(key, out List<DownloadJob>? candidates))
            _duplicateCandidates.Add(key, candidates = []);
        if (!candidates.Contains(job)) candidates.Add(job);
    }

    private void RemoveDuplicateCandidateLocked(DownloadJob job, string sourceUrl)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out Uri? uri)) return;
        RemoveDuplicateCandidateLocked(job, new DuplicateKey(_store.SourceKey(UrlPolicy.Normalize(uri)), job.Output));
    }

    private void RemoveDuplicateCandidateLocked(DownloadJob job, DuplicateKey key)
    {
        if (!_duplicateCandidates.TryGetValue(key, out List<DownloadJob>? candidates)) return;
        candidates.Remove(job);
        if (candidates.Count == 0) _duplicateCandidates.Remove(key);
    }

    private static bool MatchesSource(DownloadJob job, string normalized) =>
        Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out var source) && UrlPolicy.Normalize(source) == normalized;

    private void ReconcileDuplicateCandidateLocked(DownloadJob job, bool wasCandidate, string previousSourceUrl)
    {
        bool isCandidate = IsDuplicateCandidate(job);
        bool sourceChanged = !string.Equals(previousSourceUrl, job.SourceUrl, StringComparison.Ordinal);
        if (wasCandidate && (!isCandidate || sourceChanged))
            RemoveDuplicateCandidateLocked(job, previousSourceUrl);
        if (isCandidate && (!wasCandidate || sourceChanged))
            AddDuplicateCandidateLocked(job);
    }

    /// <summary>Raises queued change events outside every lock so handlers may call back into the engine.</summary>
    private void FlushOutbox()
    {
        lock (_outboxLock)
        {
            while (_outbox.TryDequeue(out JobSnapshot? snapshot)) JobChanged?.Invoke(snapshot);
            bool active;
            lock (_lock) active = _sessions.Count > 0 || (_browserBodies?.ActiveCount ?? 0) > 0;
            if (active != _wasActive) { _wasActive = active; ActivityChanged?.Invoke(active); }
        }
    }

    // internal services used by runners

    internal void Failpoint(string name)
    {
        if (_crashed) throw new FailpointCrash("(after crash) " + name);
        Options.Failpoint?.Invoke(name);
    }

    internal sealed class HostGateEntry(int capacity)
    {
        internal readonly SemaphoreSlim Gate = new(capacity);
        internal int Owners;
    }

    internal sealed class HostGateLease(DownloadEngine owner, string host, HostGateEntry entry) : IDisposable
    {
        private DownloadEngine? _owner = owner;
        internal SemaphoreSlim Gate => entry.Gate;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseHostGate(host, entry);
    }

    // One lease per runner (including its child workers). The runner drains
    // all worker tasks before returning the lease. A gate is never reclaimed
    // merely because its semaphore currently has no waiters.
    internal HostGateLease RentHostGate(string host)
    {
        lock (_lock)
        {
            if (!_hostGates.TryGetValue(host, out HostGateEntry? entry))
                _hostGates[host] = entry = new HostGateEntry(Math.Max(1, Options.MaxConnectionsPerHost));
            entry.Owners++;
            return new HostGateLease(this, host, entry);
        }
    }

    private void ReleaseHostGate(string host, HostGateEntry entry)
    {
        lock (_lock)
        {
            if (--entry.Owners != 0) return;
            _hostGates.Remove(host);
            entry.Gate.Dispose();
        }
    }

    // Admission hint for fair range scheduling. Keep the existing host
    // semaphore as the actual concurrency authority.
    internal int HostSessionCount(JobSession owner)
    {
        lock (_lock)
        {
            int count = 1;
            foreach (JobSession active in _sessions.Values)
                if (!ReferenceEquals(active, owner) && active.Host == owner.Host
                    && active.Job.State is not (JobState.Verifying or JobState.Converting or JobState.Finalizing))
                    count++;
            return count;
        }
    }

    internal bool HasOtherHostSession(JobSession owner) => HostSessionCount(owner) > 1;

    internal int ActiveHostGateCount { get { lock (_lock) return _hostGates.Count; } }

    internal RequestCredentials? CredentialsFor(Guid id)
    {
        lock (_lock) return _credentials.GetValueOrDefault(id);
    }

    internal void Log(Guid? jobId, string kind, string detail)
    {
        try { _store.LogEvent(jobId, kind, LogDetail(detail)); }
        catch (SqliteException) { /* logging must never take a download down */ }
    }

    // This path never inserts verbose development steps into the operational database.
    public void RecordDevelopmentStep<T>(string stage, string code, string outcome, T facts, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        Guid? caseId = null, Guid? attemptId = null, Guid? jobId = null)
    {
        if (!Options.EnableDevelopmentTrace) return;
        try { _store.TraceDevelopmentStep(caseId, attemptId, jobId, stage, code, outcome,
            JsonSerializer.Serialize(facts, typeInfo)); }
        catch (Exception) { /* optional instrumentation cannot affect acquisition */ }
    }

    private string LogDetail(string detail) =>
        Diagnostics.Scrub(Options.DiagnosticBuild is { Length: > 0 } build ? $"build={build} {detail}" : detail);

    public bool RecordBrowserDiagnostics(IReadOnlyList<BrowserDiagnostic> entries)
    {
        try
        {
            foreach (BrowserDiagnostic entry in entries)
            {
                // A mismatched development extension must not activate verbose logging in a stable desktop.
                if (entry.Kind == "development-step" && !Options.EnableDevelopmentTrace) continue;
                string detail = JsonSerializer.Serialize(new BrowserDiagnosticDetail(entry.Id, entry.Build, entry.Code, entry.Page, entry.Resource, entry.Facts), DiagnosticJson.Default.BrowserDiagnosticDetail);
                Guid? FactId(string key) => entry.Facts.TryGetProperty(key, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out Guid id) ? id : null;
                string? FactText(string key) => entry.Facts.TryGetProperty(key, out JsonElement value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                _store.LogBrowserEvent(entry.Id, FactId("caseId"), FactId("attempt"), FactId("job"),
                    entry.Kind, LogDetail(detail), entry.Utc.UtcDateTime, entry.Code, FactText("stage"),
                    AcquisitionTimelineEvent.BrowserOutcome(entry.Kind, entry.Code, FactText("state")));
            }
            return true;
        }
        catch (SqliteException) { return false; }
    }

    // Native receipts are recorded before returning to the browser, so loss of a
    // native message cannot erase the case-to-job link. IDs are advisory only;
    // no diagnostic field participates in authority, deduplication or byte identity.
    public void RecordBridgeAcquisition(BridgeRequest request, BridgeResponse? reply = null)
    {
        if (request.CaseId is not Guid caseId || request.AttemptId is not Guid attemptId) return;
        string? operation = request.BrowserBody?.Operation ?? request.Operation;
        if (request.Type == "browser-body" && operation == "append" || request.Type == "browser-managed" && operation == "watch") return;
        string stage = request.Type + (operation is null ? "" : "-" + operation);
        void Write(string code, string outcome, Guid? job = null)
        {
            // At most one row per request/phase/receipt. Stable across native retries.
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
                $"vesper-native-acquisition-v1\n{caseId:D}\n{attemptId:D}\n{request.Id}\n{stage}\n{code}\n{outcome}\n{job:D}"));
            var eventId = new Guid(hash.AsSpan(0, 16));
            _store.LogBrowserEvent(eventId, caseId, attemptId, job, "native-acquisition", "", DateTime.UtcNow, code, stage, outcome);
        }
        try
        {
            if (reply is null) { Write("request-received", "observation"); return; }
            if (reply.Results is { Count: > 0 } results)
            {
                foreach (BridgeResult result in results)
                {
                    Guid? job = Guid.TryParseExact(result.JobId, "D", out Guid id) ? id : null;
                    string outcome = result.Status is "rejected" or "failed" or "invalid" or "destination" ? "failure"
                        : request.Type is "browser-submit" or "browser-capture" && request.BrowserProof is not null
                            ? result.TransferReady == true ? "staged" : "observation"
                        : result.Status is "duplicate" or "already-submitted" ? "existing-receipt"
                        : job.HasValue && result.Status is "started" or "queued" or "accepted" ? "receipt" : "observation";
                    Write(result.Status, outcome, job);
                }
            }
            else if (reply.Ok && request.Type is "browser-body" or "browser-transfer" && reply.Data is not null)
            {
                JsonElement data = reply.Data.Value;
                Guid? job = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("jobId", out var value)
                    && value.ValueKind == JsonValueKind.String && Guid.TryParseExact(value.GetString(), "D", out Guid id) ? id : null;
                bool accepted = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("accepted", out var flag) && flag.ValueKind == JsonValueKind.True;
                Write(reply.Code, accepted && job.HasValue ? "receipt" : "observation", job);
            }
            else
            {
                string outcome = reply.Ok ? "observation" : reply.Code == "cancelled" ? "cancelled"
                    : reply.Code is "request-interrupted" or "request-error" or "app-unavailable" ? "uncertain" : "failure";
                Write(reply.Code, outcome);
            }
        }
        catch (SqliteException) { /* diagnostics must not change acquisition results */ }
    }

    private void LogRunEnd(DownloadJob job, string message)
    {
        string? host = Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out Uri? uri) ? uri.Host : null;
        string detail = $"{job.State} {job.Reason} kind={job.Kind} host={host} saved={job.Extents.TotalBytes} total={job.TotalBytes} retry={job.RetryCount} identity={job.Identity} {message}";
        string? code = job.Reason is { Length: > 0 and <= 96 } reason && reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? reason : null;
        try { _store.LogEvent(job.Id, "run-ended", LogDetail(detail), code: code, stage: "native-run", outcome: AcquisitionTimelineEvent.NativeOutcome(job.State)); }
        catch (SqliteException) { /* logging must never take a download down */ }
    }

    /// <summary>
    /// Persist a transfer metadata change before publishing it to the same DownloadJob
    /// referenced by its active runner. The mutator is invoked only on the detached copy.
    /// </summary>
    internal void UpdateJob(DownloadJob job, Action<DownloadJob> mutate)
    {
        lock (_lock)
        {
            bool wasCandidate = IsDuplicateCandidate(job);
            string previousSourceUrl = job.SourceUrl;
            DownloadJob staged = job.CopyForUpdate();
            mutate(staged);
            SaveLocked(staged);
            job.ApplyPersistedState(staged);
            ReconcileDuplicateCandidateLocked(job, wasCandidate, previousSourceUrl);
            Changed(job);
        }
        FlushOutbox();
    }

    // Persist the exclusively held new partial before any network request.
    internal void SavePartialIdentity(DownloadJob job, string identity)
    {
        lock (_lock)
        {
            if (_crashed) throw new FailpointCrash("(after crash) partial identity");
            if (!_jobs.TryGetValue(job.Id, out DownloadJob? current) || !ReferenceEquals(current, job)
                || job.PartialIdentity is not null || !job.Extents.IsEmpty || !JobStates.IsActive(job.State))
                throw new InvalidOperationException("The new partial no longer belongs to this active job.");
            using (ProcessingTiming.Measure(job.Id, ProcessingPhase.StoreWrite))
            {
                try { _store.SavePartialIdentity(job, identity); }
                catch (SqliteException ex) { throw new LocalStorageException("The download database could not be written: " + ex.Message, ex); }
            }
            job.PartialIdentity = identity;
            Changed(job);
        }
        FlushOutbox();
    }

    // The mutator is specific to CaptureMetadata and operates only on the
    // detached response candidate. No unrelated state is published.
    internal void CaptureHttpMetadata(DownloadJob job, Action<DownloadJob> mutate)
    {
        lock (_lock)
        {
            if (_crashed) throw new FailpointCrash("(after crash) response metadata");
            if (!_jobs.TryGetValue(job.Id, out DownloadJob? current) || !ReferenceEquals(current, job)
                || job.Kind != JobKind.Http || !JobStates.IsActive(job.State))
                throw new InvalidOperationException("The HTTP response no longer belongs to this active job.");
            DownloadJob staged = job.CopyForUiMutation();
            mutate(staged);
            using (ProcessingTiming.Measure(job.Id, ProcessingPhase.StoreWrite))
            {
                try { _store.SaveHttpResponseMetadata(job, staged); }
                catch (SqliteException ex) { throw new LocalStorageException("The download database could not be written: " + ex.Message, ex); }
            }
            job.FinalResourceIdentity = staged.FinalResourceIdentity;
            job.ETag = staged.ETag;
            job.LastModified = staged.LastModified;
            job.Identity = staged.Identity;
            job.TotalBytes = staged.TotalBytes;
            job.NonResumable = staged.NonResumable;
            job.AcceptsRanges = staged.AcceptsRanges;
            job.ContentType = staged.ContentType;
            job.FileName = staged.FileName;
            job.Category = staged.Category;
            job.State = staged.State;
            job.Reason = staged.Reason;
            job.Message = staged.Message;
            Changed(job);
        }
        FlushOutbox();
    }

    internal void SetPhase(DownloadJob job, JobState state)
    {
        // This API is for active phases, not terminal state changes. A terminal
        // change must still pass through the full duplicate/history machinery.
        if (state is not (JobState.Resolving or JobState.Downloading or JobState.Verifying or JobState.Converting))
            throw new ArgumentOutOfRangeException(nameof(state));
        lock (_lock)
        {
            if (_crashed) throw new FailpointCrash("(after crash) phase");
            if (job.State == state) return;
            if (!_jobs.TryGetValue(job.Id, out DownloadJob? current) || !ReferenceEquals(current, job)
                || job.State is JobState.Completed or JobState.Cancelled)
                throw new InvalidOperationException("The active download no longer owns this phase transition.");
            using (ProcessingTiming.Measure(job.Id, ProcessingPhase.StoreWrite))
            {
                try { _store.SavePhase(job, state); }
                catch (SqliteException ex) { throw new LocalStorageException("The download database could not be written: " + ex.Message, ex); }
            }
            job.State = state;
            Changed(job);
        }
        FlushOutbox();
    }

    /// <summary>
    /// Saves flushed bytes before making them visible. Retire the batch under the same lock
    /// so snapshots cannot count it twice and metadata writers see the committed version.
    /// </summary>
    internal DownloadJob CommitCheckpoint(DownloadJob job, ExtentSet next, string? mediaState, Action? retirePending = null,
        long? totalBytes = null, string? partialIdentity = null)
    {
        using var timing = ProcessingTiming.Measure(job.Id, ProcessingPhase.CheckpointCommit);
        lock (_lock)
        {
            if (job.Kind == JobKind.Hls && mediaState is not null)
                mediaState = HlsTransfer.PreserveLiveStop(job.MediaState, mediaState);
            DownloadJob copy = job.CloneForCommit(next, mediaState ?? job.MediaState);
            if (totalBytes is not null) copy.TotalBytes = totalBytes;
            if (partialIdentity is not null) copy.PartialIdentity = partialIdentity;
            SaveCheckpointLocked(copy, job.Generation,
                !string.Equals(copy.MediaState, job.MediaState, StringComparison.Ordinal));
            job.Extents = copy.Extents;
            job.Generation = copy.Generation;
            job.MediaState = copy.MediaState;
            job.TotalBytes = copy.TotalBytes;
            job.PartialIdentity = copy.PartialIdentity;
            retirePending?.Invoke();
            return copy;
        }
    }

    // Experimental ordinary HTTP lane. The ownership lock remains the
    // serialization boundary for UI mutations and checkpoint publication.
    // Grouping reduces commit count; it does not yet remove I/O from this lock.
    private void CommitGroupedHttpCheckpoints(IReadOnlyList<CheckpointCoordinator.CommitRequest> requests)
    {
        lock (_lock)
        {
            if (_crashed) throw new FailpointCrash("(after crash) grouped checkpoint");
            var valid = new List<(CheckpointCoordinator.CommitRequest Request, DownloadJob Copy, long Previous)>(requests.Count);
            foreach (var request in requests)
            {
                DownloadJob job = request.Job;
                if (job.Kind != JobKind.Http || !_jobs.TryGetValue(job.Id, out DownloadJob? current)
                    || !ReferenceEquals(current, job) || !_sessions.ContainsKey(job.Id))
                {
                    request.Completion.TrySetException(new InvalidOperationException("Checkpoint ownership changed."));
                    continue;
                }
                valid.Add((request, job.CloneForCommit(request.Next, job.MediaState), job.Generation));
            }
            if (valid.Count == 0) return;

            void Publish((CheckpointCoordinator.CommitRequest Request, DownloadJob Copy, long Previous) item)
            {
                item.Request.Job.Extents = item.Copy.Extents;
                item.Request.Job.Generation = item.Copy.Generation;
                item.Request.Retire();
                item.Request.Completion.TrySetResult(item.Copy);
            }

            void CommitOne((CheckpointCoordinator.CommitRequest Request, DownloadJob Copy, long Previous) item)
            {
                try { SaveCheckpointLocked(item.Copy, item.Previous, mediaChanged: false); Publish(item); }
                catch (Exception ex) { item.Request.Completion.TrySetException(ex); }
            }

            if (valid.Count == 1) { CommitOne(valid[0]); return; }
            try
            {
                using (ProcessingTiming.Measure(Guid.Empty, ProcessingPhase.CheckpointGroup, valid.Count))
                    _store.SaveCheckpointBatch(valid.Select(x => (x.Copy, x.Previous)).ToArray());
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // Constraint/stale-row rejection rolls the transaction back.
                // Retry separately so one rejected row cannot stop unrelated jobs.
                foreach (var item in valid) CommitOne(item);
                return;
            }
            catch (SqliteException ex)
            {
                throw new LocalStorageException("The download database could not be written: " + ex.Message, ex);
            }
            Checkpoints!.RecordGroup(valid.Count);
            foreach (var item in valid) Publish(item);
        }
    }

    internal DownloadJob? CaptureHttpManifestSnapshot(DownloadJob job, long manifestGeneration)
    {
        lock (_lock)
        {
            if (_crashed) throw new FailpointCrash("(after crash) recovery snapshot");
            if (job.Kind != JobKind.Http || job.Generation <= manifestGeneration || job.Extents.IsEmpty
                || job.PartialIdentity is null || job.PendingFinalPath is not null || job.FinalPath is not null
                || !_jobs.TryGetValue(job.Id, out DownloadJob? current) || !ReferenceEquals(current, job))
                return null;
            // Published extents are immutable. Capture the latest persisted metadata,
            // not an older checkpoint copy that could omit a new checksum obligation.
            return job.CopyForUiMutation();
        }
    }

    internal bool WriteManifest(DownloadJob committed, SafeFileHandle? livePartial = null)
    {
        using var timing = ProcessingTiming.Measure(committed.Id, ProcessingPhase.RecoveryManifest);
        try { RecoveryManifest.Write(committed, livePartial); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Log(committed.Id, "manifest", "Recovery file could not be written: " + ex.Message);   // auxiliary: never fatal
            return false;
        }
    }

    private void SaveLocked(DownloadJob job, string? submissionId = null, Guid? caseId = null, Guid? attemptId = null,
        string? addedDetail = null)
    {
        if (_crashed) throw new FailpointCrash("(after crash) save");
        using var timing = ProcessingTiming.Measure(job.Id, ProcessingPhase.StoreWrite);
        try { _store.Save(job, submissionId, caseId, attemptId, addedDetail); }
        catch (SqliteException ex) { throw new LocalStorageException("The download database could not be written: " + ex.Message, ex); }
    }

    private void SaveCheckpointLocked(DownloadJob job, long previousGeneration, bool mediaChanged)
    {
        if (_crashed) throw new FailpointCrash("(after crash) checkpoint");
        using var timing = ProcessingTiming.Measure(job.Id, ProcessingPhase.StoreWrite);
        try { _store.SaveCheckpoint(job, previousGeneration, mediaChanged); }
        catch (SqliteException ex) { throw new LocalStorageException("The download database could not be written: " + ex.Message, ex); }
    }

    // scheduling

    /// <summary>Starts as many queued jobs as the limits allow. Safe to call at any time, from any thread.</summary>
    internal void ScheduleNext()
    {
        lock (_lock)
        {
            if (_disposed || _crashed) return;

            foreach (DownloadJob job in _jobs.Values.Where(j => j.Reason == "browser-queued"
                && j.BrowserProof is { AwaitingConfirmation: true } && j.NextRetryUtc <= DateTime.UtcNow).ToArray())
            {
                bool wasCandidate = IsDuplicateCandidate(job);
                string previousSource = job.SourceUrl;
                PersistUiMutationLocked(job, pending =>
                {
                    pending.State = JobState.Cancelled;
                    pending.Reason = BrowserFallbackOutcome.Reason;
                    pending.Message = BrowserFallbackOutcome.Message;
                    pending.NextRetryUtc = null;
                });
                ReconcileDuplicateCandidateLocked(job, wasCandidate, previousSource);
                Changed(job);
            }
            bool networkCostBlocked = UpdateMeteredNetworkWaitsLocked();

            foreach (Guid id in _forced.ToArray())
            {
                if (_cancelling.Contains(id)) continue;
                if (_jobs.TryGetValue(id, out DownloadJob? job) && job.State == JobState.Queued && !_sessions.ContainsKey(id)) StartSession(job);
                else if (!_sessions.ContainsKey(id)) _forced.Remove(id);
            }

            if (!networkCostBlocked && Options.Schedule.IsOpen(DateTime.Now))
            {
                while (_sessions.Count(s => !_forced.Contains(s.Key)) + (_browserBodies?.ActiveCount ?? 0) < Options.MaxConcurrentJobs
                    && PickNext() is { } next)
                    StartSession(next);
            }
            else
            {
                foreach (JobSession session in _sessions.Values.Where(s => !_forced.Contains(s.Job.Id)
                    && s.Intent == StopIntent.None
                    && s.Job.State is not (JobState.Verifying or JobState.Converting or JobState.Finalizing)))
                {
                    session.Intent = networkCostBlocked ? StopIntent.MeteredNetwork : StopIntent.Window;
                    session.Cts.Cancel();
                }
            }
            ArmWakeTimer();
        }
        FlushOutbox();
    }

    private DownloadJob? PickNext()
    {
        var activePerHost = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (JobSession session in _sessions.Values)
            activePerHost[session.Host] = activePerHost.GetValueOrDefault(session.Host) + 1;

        DownloadJob? best = null;
        int bestHostCount = 0;
        foreach (DownloadJob job in _jobs.Values)
        {
            if (job.State != JobState.Queued || job.Reason == "browser-queued"
                || _sessions.ContainsKey(job.Id) || _cancelling.Contains(job.Id)) continue;
            int hostCount = activePerHost.GetValueOrDefault(HostOf(job));
            if (hostCount >= Options.MaxJobsPerHost) continue;
            // Keep the existing priority, host fairness and queue-order comparison.
            if (best is null || job.Priority > best.Priority
                || job.Priority == best.Priority && (hostCount < bestHostCount
                    || hostCount == bestHostCount && job.QueueOrder < best.QueueOrder))
            {
                best = job;
                bestHostCount = hostCount;
            }
        }
        return best;
    }

    private static string HostOf(DownloadJob job) =>
        Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out Uri? uri) ? uri.Host.ToLowerInvariant() : "";

    private void StartSession(DownloadJob job)
    {
        var session = new JobSession(this, job);
        _sessions[job.Id] = session;
        JobState oldState = job.State;
        string oldMessage = job.Message;
        DateTime? oldRetry = job.NextRetryUtc;
        long? oldElapsed = job.DeliveryElapsedMilliseconds;
        job.DeliveryElapsedMilliseconds = null;
        job.State = JobState.Resolving;
        job.Message = "";
        job.NextRetryUtc = null;
        try { SaveLocked(job); }
        catch
        {
            // A refused SQLite write must not leave a phantom active job or its CTS alive.
            job.State = oldState;
            job.Message = oldMessage;
            job.NextRetryUtc = oldRetry;
            job.DeliveryElapsedMilliseconds = oldElapsed;
            _sessions.Remove(job.Id);
            session.Dispose();
            throw;
        }
        Changed(job);
        EnsurePump();
        Task running = session.RunTask = Task.Run(() => RunSessionAsync(session));
        _runningTasks.Add(running);
        _ = running.ContinueWith(task => { lock (_lock) _runningTasks.Remove(task); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunSessionAsync(JobSession session)
    {
        RunOutcome outcome;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        long localRevision = session.Limiter.Revision, globalRevision = GlobalLimiter.Revision;
        bool timingEligible = session.CommittedAtStart == 0 && session.Job.RetryCount == 0
            && string.IsNullOrEmpty(session.Job.PreviousUrls) && session.Limiter.BytesPerSecond == 0
            && GlobalLimiter.BytesPerSecond == 0;
        if (Options.EnableDevelopmentTrace) _http.SetDevelopmentJob(session.Job.Id);
        try
        {
            outcome = await new JobRunner(this, session, _http).RunAsync().ConfigureAwait(false);
        }
        catch (FailpointCrash)
        {
            // Simulated process death: persist nothing more, exactly like a real crash.
            lock (_lock) { _crashed = true; _sessions.Remove(session.Job.Id); }
            session.Dispose();
            return;
        }
        catch (Exception ex)
        {
            outcome = RunOutcome.NeedsAttention("unexpected", "Unexpected error: " + ex.Message);
        }
        finally { if (Options.EnableDevelopmentTrace) _http.SetDevelopmentJob(null); }
        TimeSpan? elapsed = timingEligible && session.Limiter.Revision == localRevision
            && GlobalLimiter.Revision == globalRevision ? System.Diagnostics.Stopwatch.GetElapsedTime(started) : null;
        OnRunFinished(session, outcome, elapsed);
    }

    private void OnRunFinished(JobSession session, RunOutcome outcome, TimeSpan? elapsed)
    {
        DownloadJob job = session.Job;
        try
        {
            lock (_lock)
            {
                // A published stopped state must not retain the partial-file handle.
                // Resume, restart and inspection are legal as soon as that state is visible.
                session.CloseFile();
                _sessions.Remove(job.Id);
                _forced.Remove(job.Id);
                bool progressed = job.Extents.TotalBytes > session.CommittedAtStart;
                if (session.Intent == StopIntent.BrowserFallback && outcome.State != JobState.Completed
                    && job.PendingFinalPath is null)
                    outcome = BrowserFallbackOutcome;
                if (session.Intent == StopIntent.Cancel && outcome.State != JobState.Completed
                    && job.State != JobState.Completed && job.PendingFinalPath is null)
                    outcome = new RunOutcome(JobState.Cancelled, "cancelled", "Cancelling download.");
                try
                {
                    // Publication has already committed the completed record while the verified
                    // handle was pinned. Do not write the identical row again just to release
                    // the session. Preserve the final event and any genuinely new media timing.
                    bool unchangedCompletion = !_crashed && Options.SkipRedundantCompletionSave
                        && outcome.State == JobState.Completed && job.State == JobState.Completed
                        && job.FinalPath is not null && job.PendingFinalPath is null && job.CompletedUtc is not null
                        && job.PublishedSha256 is { Length: 64 }
                        && job.Reason == outcome.Reason && job.Message == outcome.Message
                        && job.RetryCount == 0
                        && job.DeliveryElapsedMilliseconds == MediaDeliveryHistory.EligibleElapsed(job, elapsed);
                    if (!unchangedCompletion)
                    {
                        bool wasCandidate = IsDuplicateCandidate(job);
                        string previousSourceUrl = job.SourceUrl;
                        DownloadJob updated = job.CopyForUpdate();
                        ApplyOutcome(updated, outcome, progressed);
                        updated.DeliveryElapsedMilliseconds = outcome.State == JobState.Completed
                            ? MediaDeliveryHistory.EligibleElapsed(updated, elapsed) : null;
                        SaveLocked(updated);
                        job.ApplyPersistedState(updated);
                        ReconcileDuplicateCandidateLocked(job, wasCandidate, previousSourceUrl);
                    }
                    Changed(job);
                    LogRunEnd(job, outcome.Message);
                }
                catch (LocalStorageException ex)
                {
                    // Keep the live record at its last committed state. Startup will recover
                    // the durable active state if the database stays unavailable.
                    Log(job.Id, "save-failed", ex.Message);
                    if (!_disposed && !_crashed)
                    {
                        _pendingRunOutcomes[job.Id] = new PendingRunOutcome(job, job.CopyForUiMutation(), outcome,
                            progressed, DateTime.UtcNow.AddSeconds(1), Failures: 0);
                        ArmWakeTimer();
                    }
                }
            }
        }
        catch (FailpointCrash) { _crashed = true; }
        catch (LocalStorageException ex) { Log(job.Id, "save-failed", ex.Message); }
        finally { session.Dispose(); }

        ScheduleNext();
        FlushOutbox();
        StopPumpIfIdle();
    }

    private void ApplyOutcome(DownloadJob job, RunOutcome outcome, bool progressed)
    {
        job.Reason = outcome.Reason;
        job.Message = outcome.Message;
        if (progressed) job.RetryCount = 0;

        switch (outcome.State)
        {
            case JobState.Completed:
                break;   // FinalizeAsync already wrote the Completed state
            case JobState.WaitingForRetry:
                job.RetryCount++;
                if (_retry.ShouldGiveUp(job.RetryCount))
                {
                    job.State = JobState.Failed;
                    job.NextRetryUtc = null;
                    job.Message = $"Stopped after {job.RetryCount} failed attempts. {outcome.Message} Saved data was kept; resume to try again.";
                }
                else
                {
                    TimeSpan delay = _retry.Delay(job.RetryCount - 1, outcome.RetryAfter);
                    job.State = JobState.WaitingForRetry;
                    DateTime now = DateTime.UtcNow;
                    job.NextRetryUtc = now.AddTicks(Math.Min(delay.Ticks, DateTime.MaxValue.Ticks - now.Ticks));
                    job.Message = $"{outcome.Message} Retrying in {Math.Ceiling(delay.TotalSeconds)} s.";
                }
                break;
            case JobState.WaitingForNetwork:
                job.State = JobState.WaitingForNetwork;
                job.NextRetryUtc = outcome.Reason is "metered-network" or "network-cost-unknown"
                    ? null : DateTime.UtcNow.AddMinutes(2);   // safety net if the network event is missed
                break;
            default:
                job.State = outcome.State;
                job.NextRetryUtc = null;
                break;
        }
    }

    // timers (one wake-up timer, one progress pump; neither runs when there is nothing to do)

    private void ArmWakeTimer()
    {
        if (_disposed) return;
        DateTime? next = _jobs.Values.Where(j => (j.State is JobState.WaitingForRetry or JobState.WaitingForNetwork
            || j.State == JobState.Queued && j.Reason == "browser-queued") && j.NextRetryUtc is not null)
            .Select(j => j.NextRetryUtc!.Value).DefaultIfEmpty(DateTime.MaxValue).Min();
        if (next == DateTime.MaxValue) next = null;
        DateTime? pendingRunOutcome = _pendingRunOutcomes.Values.Select(pending => pending.RetryAt)
            .DefaultIfEmpty(DateTime.MaxValue).Min();
        if (pendingRunOutcome != DateTime.MaxValue && (next is null || pendingRunOutcome < next))
            next = pendingRunOutcome;
        if (Options.Schedule.NextBoundary(DateTime.Now) is { } boundary)
        {
            DateTime boundaryUtc = boundary.ToUniversalTime();
            next = next is null || boundaryUtc < next ? boundaryUtc : next;
        }

        _wakeTimer ??= new Timer(_ => OnWake(), null, Timeout.Infinite, Timeout.Infinite);
        // A far-off retry is revisited later within the range supported by Timer.Change.
        _wakeTimer.Change(next is null ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(
            Math.Clamp((next.Value - DateTime.UtcNow).TotalMilliseconds, 50, TimeSpan.FromDays(1).TotalMilliseconds)),
            Timeout.InfiniteTimeSpan);
    }

    private void RetrySchedulingSoonLocked()
    {
        if (_disposed || _crashed) return;
        _wakeTimer ??= new Timer(_ => OnWake(), null, Timeout.Infinite, Timeout.Infinite);
        _wakeTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
    }

    private void OnWake()
    {
        lock (_lock)
        {
            if (_disposed || _crashed) return;

            DateTime now = DateTime.UtcNow;
            RetryPendingRunOutcomesLocked(now);
            foreach (DownloadJob job in _jobs.Values.Where(j => j.State is JobState.WaitingForRetry or JobState.WaitingForNetwork
                && j.NextRetryUtc is { } due && due <= now && !_sessions.ContainsKey(j.Id)))
            {
                try
                {
                    PersistUiMutationLocked(job, static pending =>
                    {
                        pending.State = JobState.Queued;
                        pending.NextRetryUtc = null;
                    });
                    Changed(job);
                }
                catch (LocalStorageException ex) { Log(job.Id, "wake-save-failed", ex.Message); }
            }
        }

        try { ScheduleNext(); }
        catch (LocalStorageException ex)
        {
            lock (_lock)
            {
                if (_disposed || _crashed) return;
                Log(null, "wake-start-failed", ex.Message);
                // A queued job has no retry timestamp after waking. Re-arm the one-shot timer.
                RetrySchedulingSoonLocked();
            }
            FlushOutbox();
        }
    }

    private void RetryPendingRunOutcomesLocked(DateTime now)
    {
        foreach ((Guid id, PendingRunOutcome pending) in _pendingRunOutcomes
            .Where(pair => pair.Value.RetryAt <= now).ToArray())
        {
            if (!_jobs.TryGetValue(id, out DownloadJob? job) || !ReferenceEquals(job, pending.Job)
                || _sessions.ContainsKey(id) || _cancelling.Contains(id) || IsCleanupPending(job)
                || !SamePendingRunState(job, pending.Expected))
            {
                _pendingRunOutcomes.Remove(id);
                continue;
            }

            DownloadJob updated = job.CopyForUpdate();
            ApplyOutcome(updated, pending.Outcome, pending.Progressed);
            try { SaveLocked(updated); }
            catch (LocalStorageException ex)
            {
                int failures = Math.Min(pending.Failures + 1, 6);
                int seconds = Math.Min(60, 1 << failures);
                _pendingRunOutcomes[id] = pending with { RetryAt = now.AddSeconds(seconds), Failures = failures };
                Log(id, "run-outcome-save-retry", ex.Message);
                continue;
            }

            bool wasCandidate = IsDuplicateCandidate(job);
            string previousSourceUrl = job.SourceUrl;
            _pendingRunOutcomes.Remove(id);
            job.ApplyPersistedState(updated);
            ReconcileDuplicateCandidateLocked(job, wasCandidate, previousSourceUrl);
            Changed(job);
            LogRunEnd(job, pending.Outcome.Message);
        }
    }

    private static bool SamePendingRunState(DownloadJob current, DownloadJob expected) =>
        current.State == expected.State && current.Reason == expected.Reason
        && current.SourceUrl == expected.SourceUrl && current.FinalResourceIdentity == expected.FinalResourceIdentity
        && ReferenceEquals(current.Extents, expected.Extents) && current.Generation == expected.Generation
        && current.TotalBytes == expected.TotalBytes && current.PartialIdentity == expected.PartialIdentity
        && current.MediaPlanJson == expected.MediaPlanJson && current.MediaState == expected.MediaState
        && current.MediaExpiresAt == expected.MediaExpiresAt && current.ExpectedSha256 == expected.ExpectedSha256
        && current.PieceMapJson == expected.PieceMapJson && current.Output == expected.Output
        && current.PendingFinalPath == expected.PendingFinalPath
        && current.PendingConversionBytes == expected.PendingConversionBytes
        && current.PendingConversionDigest == expected.PendingConversionDigest
        && current.PendingConversionIdentity == expected.PendingConversionIdentity
        && current.PublicationCopyIdentity == expected.PublicationCopyIdentity
        && current.RetryCount == expected.RetryCount && current.NextRetryUtc == expected.NextRetryUtc;

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) WakeWaiting(includeRetry: false);
    }

    /// <summary>Wakes jobs that wait for connectivity (and optionally those in backoff), e.g. after sleep or a network change.</summary>
    public void WakeWaiting(bool includeRetry = true)
    {
        lock (_lock)
        {
            if (_disposed) return;
            foreach (DownloadJob job in _jobs.Values.Where(j => !_sessions.ContainsKey(j.Id)
                && (j.State == JobState.WaitingForNetwork || (includeRetry && j.State == JobState.WaitingForRetry))))
            {
                try
                {
                    PersistUiMutationLocked(job, static pending =>
                    {
                        pending.State = JobState.Queued;
                        pending.NextRetryUtc = null;
                    });
                    Changed(job);
                }
                catch (LocalStorageException ex) { Log(job.Id, "wake-save-failed", ex.Message); }
            }
        }
        try { ScheduleNext(); }
        catch (LocalStorageException ex)
        {
            lock (_lock)
            {
                if (_disposed || _crashed) return;
                Log(null, "wake-start-failed", ex.Message);
                RetrySchedulingSoonLocked();
            }
            FlushOutbox();
        }
    }

    private void EnsurePump()
    {
        _pumpTimer ??= new Timer(_ => PumpTick(), null, Options.ProgressInterval, Options.ProgressInterval);
    }

    private void StopPumpIfIdle()
    {
        lock (_lock)
        {
            if (_sessions.Count > 0 || _pumpTimer is null) return;
            _pumpTimer.Dispose();
            _pumpTimer = null;
        }
    }

    private void PumpTick()
    {
        List<JobSnapshot> batch;
        lock (_lock)
        {
            if (_sessions.Count == 0) return;
            foreach (JobSession session in _sessions.Values) session.Sample();
            batch = [.. _sessions.Values.Select(s => SnapshotLocked(s.Job))];
        }
        Progress?.Invoke(batch);
    }

    private OperationLease EnterOperation(CancellationToken ct = default)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var lease = new OperationLease(this, CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token));
            _activeOperations++;
            return lease;
        }
    }

    private sealed class OperationLease(DownloadEngine engine, CancellationTokenSource cancellation) : IDisposable
    {
        public CancellationToken Token => cancellation.Token;

        public void Dispose()
        {
            cancellation.Dispose();
            lock (engine._lock)
            {
                if (--engine._activeOperations == 0)
                    engine._operationsDrained?.TrySetResult();
            }
        }
    }

    /// <summary>Stop transfers before releasing their network and storage resources.</summary>
    private Task? _disposalCompletion;

    public void Dispose() => _ = DisposeAndGetCompletion(TimeSpan.FromSeconds(20));

    // The production wait is bounded. An owner that must reopen the same
    // storage needs the actual completion, including release faults.
    internal Task DisposeAndGetCompletion(TimeSpan synchronousWait, Func<Task>? beforeRelease = null,
        Action<Func<string>>? observeDrain = null)
    {
        TaskCompletionSource<Task>? releaseStarted = null;
        try
        {
            Task[] running;
            Task[] cancellations;
            Task operations;
            Task wake;
            Task pump;
            lock (_lock)
            {
                if (_disposed) return _disposalCompletion!;
                _disposed = true;
                releaseStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _disposalCompletion = releaseStarted.Task.Unwrap();
                cancellations = new Task[_sessions.Count];
                int cancellationIndex = 0;
                foreach (JobSession session in _sessions.Values)
                {
                    session.Intent = StopIntent.Shutdown;
                    cancellations[cancellationIndex++] = session.BeginDisposalCancellation();
                }
                running = [.. _runningTasks];
                operations = _activeOperations == 0 ? Task.CompletedTask
                    : (_operationsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                wake = _wakeTimer?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                pump = _pumpTimer?.DisposeAsync().AsTask() ?? Task.CompletedTask;
                _wakeTimer = null;
                _pumpTimer = null;
            }
            Task engineCancellation = _shutdown.CancelAsync();
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            DisposeMeteredNetworkWatcher();
            Task drain = Task.WhenAll([.. running, .. cancellations, engineCancellation, operations, wake, pump]);
            // Optional QA snapshot of outstanding tasks; does not delay release.
            if (observeDrain is not null)
                observeDrain(() => $"running={string.Join(",", running.Select(t => t.Status))} cancels={string.Join(",", cancellations.Select(t => t.Status))} " +
                    $"shutdown={engineCancellation.Status} operations={operations.Status} wake={wake.Status} pump={pump.Status} drain={drain.Status}");
            // Do not close SQLite or the transport underneath an operation that is still unwinding.
            Task release = drain.ContinueWith(async completed =>
            {
                _ = completed.Exception;
                try
                {
                    if (beforeRelease is not null) await beforeRelease().ConfigureAwait(false);
                }
                finally
                {
                    _browserBodies?.Dispose();
                    _conversionSlot.Dispose();
                    _remuxSlots.Dispose();
                    // Runner leases have drained above; any remaining gates belong to
                    // an external owner and are released by that owner's lease.
                    Checkpoints?.Dispose();
                    CheckpointFlushGate?.Dispose();
                    _http.Dispose();
                    _store.Dispose();
                    _shutdown.Dispose();
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
            releaseStarted.SetResult(release);
            try
            {
                if (!release.Wait(synchronousWait))
                    System.Diagnostics.Trace.WriteLine("Download shutdown is still draining.", "VESPER");
            }
            catch (AggregateException ex) { System.Diagnostics.Trace.WriteLine(ex.Message, "VESPER shutdown"); }
            return _disposalCompletion;
        }
        catch (Exception ex)
        {
            releaseStarted?.TrySetException(ex);
            throw;
        }
    }
}