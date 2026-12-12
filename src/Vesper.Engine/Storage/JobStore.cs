using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Vesper.Engine;

public sealed record AcquisitionTimelineEvent(Guid? EventId, Guid? CaseId, Guid? AttemptId, Guid? JobId, string Utc, string Kind, string Detail,
    string? Code = null, string? Stage = null, string? Outcome = null)
{
    // Unknown evidence stays unknown. These classes describe an observation, not a root-cause diagnosis.
    public string? FailureClass => Outcome is "failure" or "retry" or "miss" ? Code switch
    {
        "protected" or "drm-protected" or "unsupported" or "unsupported-manifest" => "unsupported",
        "rate-limited" or "site-refused" or "authorization-required" or "login-required" or "browser-context" or "region-restricted" => "access",
        "source-expired" or "expired" => "expiry",
        "source-changed" when Stage is "player" or "binding" => "player-binding",
        "player-missing" or "butterfly-missing" => "player-binding",
        "no-reusable-source" or "source-changed" or "proof-unavailable" => "source-evidence",
        "no-media" or "no-choices" or "no-matching-format" => "format-discovery",
        "ownership-uncertain" or "possible-dual-ownership" => "ownership",
        "network" or "network-failure" or "timeout" or "browser-response" => "transport",
        "hash-mismatch" or "invalid-media" or "identity-mismatch" or "media-validation" or "incomplete" or "recovery-integrity-missing" => "integrity",
        "disk-full" or "save-failed" or "storage" => "storage",
        _ when Outcome == "miss" => "ownership",
        _ when Stage is "submit" or "media-select" or "smart-submit" or "native-accept" => "submission",
        _ when Stage is "browser-copy" or "generated-copy" => "browser-copy",
        _ => "unknown"
    } : null;

    internal static string BrowserOutcome(string kind, string code, string? state) => kind switch
    {
        "media-failed" or "download-failed" => code is "ownership-uncertain" or "uncertain-finish" ? "uncertain"
            : code == "cancelled" ? "cancelled" : "failure",
        "chrome-miss" => "miss",
        "chrome-result" => code == "complete" ? "chrome-completed" : code == "interrupted" ? "chrome-interrupted" : "observation",
        "handoff" => code == "possible-dual-ownership" ? "uncertain" : "observation",
        "acquisition" => code switch
        {
            "native-accepted" or "early-intercepted" or "late-recovered" or "copy-accepted" or "accepted" or "queued" or "started" => "receipt",
            "ownership-overlap" => "uncertain",
            "duplicate" => "existing-receipt",
            "managed-chrome-completed" => "chrome-completed",
            "copy-cancelled" or "cancelled" => "cancelled",
            "copy-uncertain" or "uncertain-finish" => "uncertain",
            "copy-failed" or "rejected" => "failure",
            _ when state == "failed" => "failure",
            _ => "observation"
        },
        _ => "observation"
    };

    internal static string NativeOutcome(JobState state) => state switch
    {
        JobState.Completed => "completed",
        JobState.Cancelled => "cancelled",
        JobState.WaitingForRetry or JobState.WaitingForNetwork => "retry",
        JobState.Failed or JobState.Suspect or JobState.NeedsLink or JobState.NeedsAttention => "failure",
        _ => "observation"
    };
}

public sealed class StoreTooNewException(int found, int supported)
    : Exception($"The VESPER database was created by a newer version (schema {found}; this build understands {supported}). It was left untouched.");

/// <summary>
/// The authoritative durable state. SQLite in WAL mode with synchronous=FULL, so a committed
/// checkpoint survives power loss. Only the engine writes here.
/// </summary>
public sealed partial class JobStore : IDisposable
{
    private static readonly string[] JournalSuffixes = ["-wal", "-shm", "-journal"];
    // Index + 1 is the schema version. Append only; never edit a shipped migration.
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE jobs (
          id TEXT PRIMARY KEY, kind INTEGER NOT NULL, source_url TEXT NOT NULL, previous_urls TEXT NOT NULL DEFAULT '',
          file_name TEXT NOT NULL, name_locked INTEGER NOT NULL DEFAULT 0, destination TEXT NOT NULL, partial_path TEXT NOT NULL,
          final_path TEXT, pending_final_path TEXT, total_bytes INTEGER, extents TEXT NOT NULL DEFAULT '', committed_bytes INTEGER NOT NULL DEFAULT 0,
          state INTEGER NOT NULL, reason TEXT NOT NULL DEFAULT '', message TEXT NOT NULL DEFAULT '', priority INTEGER NOT NULL DEFAULT 0,
          queue_order INTEGER NOT NULL DEFAULT 0, speed_limit INTEGER NOT NULL DEFAULT 0,
          created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, completed_utc TEXT, retry_count INTEGER NOT NULL DEFAULT 0, next_retry_utc TEXT,
          etag TEXT, last_modified TEXT, accepts_ranges INTEGER NOT NULL DEFAULT 0, identity_level INTEGER NOT NULL DEFAULT 0, content_type TEXT,
          category TEXT NOT NULL DEFAULT '', referer TEXT, user_agent TEXT, expected_sha256 TEXT, piece_map TEXT,
          rescue_candidate INTEGER NOT NULL DEFAULT 0, rescue_mode INTEGER NOT NULL DEFAULT 0, sha256_verified INTEGER NOT NULL DEFAULT 0,
          unverified_resume INTEGER NOT NULL DEFAULT 0, non_resumable INTEGER NOT NULL DEFAULT 0, media_state TEXT, generation INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_jobs_state ON jobs(state);
        CREATE TABLE submissions (request_id TEXT PRIMARY KEY, job_id TEXT NOT NULL, created_utc TEXT NOT NULL);
        CREATE TABLE events (id INTEGER PRIMARY KEY AUTOINCREMENT, job_id TEXT, utc TEXT NOT NULL, kind TEXT NOT NULL, detail TEXT NOT NULL);
        """,
        """
        ALTER TABLE jobs ADD COLUMN original_page_url TEXT;
        ALTER TABLE jobs ADD COLUMN media_provider TEXT;
        ALTER TABLE jobs ADD COLUMN media_id TEXT;
        ALTER TABLE jobs ADD COLUMN media_quality TEXT;
        ALTER TABLE jobs ADD COLUMN media_thumbnail_url TEXT;
        ALTER TABLE jobs ADD COLUMN media_expires_at TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN media_plan_json TEXT;
        ALTER TABLE jobs ADD COLUMN media_format_id TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN media_output INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE jobs ADD COLUMN pending_conversion_bytes INTEGER;
        ALTER TABLE jobs ADD COLUMN pending_conversion_digest TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN browser_proof TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN media_metadata_json TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN published_sha256 TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN partial_identity TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN final_resource_identity TEXT;
        ALTER TABLE jobs ADD COLUMN published_file_identity TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN pending_conversion_identity TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN publication_copy_identity TEXT;
        """,
        """
        ALTER TABLE jobs ADD COLUMN delivery_elapsed_ms INTEGER;
        """,
        """
        ALTER TABLE events ADD COLUMN event_id TEXT;
        ALTER TABLE events ADD COLUMN case_id TEXT;
        ALTER TABLE events ADD COLUMN attempt_id TEXT;
        CREATE UNIQUE INDEX events_event_id ON events(event_id) WHERE event_id IS NOT NULL;
        CREATE INDEX events_case_id ON events(case_id);
        CREATE INDEX events_job_id ON events(job_id);
        """,
        """
        ALTER TABLE events ADD COLUMN outcome_code TEXT;
        ALTER TABLE events ADD COLUMN outcome_stage TEXT;
        ALTER TABLE events ADD COLUMN outcome_type TEXT;
        """
    ];

    public static int SchemaVersion => Migrations.Length;

    private readonly SqliteConnection _db;
    private readonly string _path;
    private readonly object _gate = new();
    private byte[]? _sourceKey;
    private SqliteCommand? _checkpointCommand;
    private int _eventsSinceTrim;
    private DevelopmentTraceWriter? _developmentTrace;
    private string? _developmentTracePath => _developmentTrace?.Path;

    public void EnableDevelopmentTrace(string? build)
    {
        lock (_gate)
        {
            if (_developmentTrace is not null) return;
            _developmentTrace = new DevelopmentTraceWriter(Path.Combine(Path.GetDirectoryName(_path)!, "development-trace.jsonl"), build);
            TraceEvent(null, null, null, null, DateTime.UtcNow, "trace-started", "", "trace-started", "native-startup", "observation");
        }
    }

    private void TraceEvent(Guid? eventId, Guid? caseId, Guid? attemptId, Guid? jobId, DateTime utc,
        string kind, string detail, string? code, string? stage, string? outcome)
    {
        _developmentTrace?.Enqueue(new AcquisitionTimelineEvent(eventId, caseId, attemptId, jobId, Iso(utc),
            kind, detail, code, stage, outcome));
    }

    internal void TraceDevelopmentStep(Guid? caseId, Guid? attemptId, Guid? jobId, string stage, string code, string outcome, string detail)
    {
        TraceEvent(null, caseId, attemptId, jobId, DateTime.UtcNow, "development-step", detail, code, stage, outcome);
    }

    public bool RecoveredFromCorruption { get; private set; }
    public string? CorruptBackupPath { get; private set; }

    private JobStore(string path)
    {
        _path = path;
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString());
        try { _db.Open(); }
        catch { _db.Dispose(); throw; }
    }

    /// <summary>
    /// Opens the database, migrating if needed. A damaged database is quarantined (renamed, never deleted)
    /// and replaced with an empty one so the app still starts; the caller may then import recovery manifests.
    /// </summary>
    public static JobStore Open(string path) => Open(path, enableEnvelope: false);

    internal static JobStore Open(string path, bool enableEnvelope)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string? interruptedBackup = RecoverQuarantine(path);
        if (interruptedBackup is not null) return OpenAfterQuarantine(path, interruptedBackup, enableEnvelope);
        try { return OpenInitialized(path, enableEnvelope); }
        catch (SqliteException ex) when (File.Exists(path) && (ex.SqliteErrorCode is 11 or 26))
        {
            return OpenAfterQuarantine(path, Quarantine(path, keepMarker: true), enableEnvelope);
        }
    }

    private static JobStore OpenInitialized(string path, bool enableEnvelope)
    {
        var store = new JobStore(path);
        try
        {
            store.Initialize();
            if (enableEnvelope && store._envelope is null) store.UpgradeToEnvelope();
            return store;
        }
        catch { store.Dispose(); throw; }
    }

    private static JobStore OpenAfterQuarantine(string path, string backup, bool enableEnvelope)
    {
        JobStore store = OpenInitialized(path, enableEnvelope);
        store.RecoveredFromCorruption = true;
        store.CorruptBackupPath = backup;
        return store;
    }

    internal void FinishQuarantineRecovery() => File.Delete(QuarantineMarker(_path));

    internal static string Quarantine(string path, bool keepMarker = false)
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        string target = $"{path}.corrupt-{stamp}-{Guid.NewGuid():N}";
        var moved = new List<(string Original, string Archived)>(JournalSuffixes.Length + 1);
        string pending = QuarantineMarker(path);
        string staged = target + ".marker.tmp";
        try
        {
            using (var marker = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.Write(Encoding.UTF8.GetBytes(Path.GetFileName(target)));
                marker.Flush(flushToDisk: true);
            }
            File.Move(staged, pending);
        }
        finally { if (File.Exists(staged)) File.Delete(staged); }

        try
        {
            // Move the database last so startup can tell whether to restore the journals.
            foreach (string suffix in JournalSuffixes.Append(""))
            {
                string original = path + suffix;
                if (suffix.Length != 0 && !QuarantineFileExists(original)) continue;
                string archived = target + suffix;
                File.Move(original, archived);
                moved.Add((original, archived));
            }
        }
        catch (Exception originalError)
        {
            var restoreErrors = new List<Exception>();
            for (int i = moved.Count - 1; i >= 0; i--)
            {
                try { File.Move(moved[i].Archived, moved[i].Original); }
                catch (Exception restoreError) { restoreErrors.Add(restoreError); }
            }

            if (restoreErrors.Count == 0)
            {
                try { File.Delete(pending); }
                catch (Exception markerError) { restoreErrors.Add(markerError); }
            }
            if (restoreErrors.Count != 0)
                throw new IOException(
                    "Database recovery could not restore every original file. The archived files were kept for manual recovery.",
                    new AggregateException([originalError, .. restoreErrors]));
            throw;
        }

        if (!keepMarker) File.Delete(pending);
        return target;
    }

    private static string QuarantineMarker(string path) => path + ".quarantine-pending";

    private static string? RecoverQuarantine(string path)
    {
        string marker = QuarantineMarker(path);
        if (!QuarantineFileExists(marker)) return null;

        string prefix = Path.GetFileName(path) + ".corrupt-";
        int nameLength = Encoding.UTF8.GetByteCount(prefix) + 14 + 1 + 32;
        string name;
        using (var file = File.OpenRead(marker))
        {
            if (file.Length != nameLength) throw new IOException("The database recovery marker is incomplete.");
            byte[] bytes = new byte[nameLength];
            file.ReadExactly(bytes);
            name = Encoding.UTF8.GetString(bytes);
        }
        if (name.Length != prefix.Length + 14 + 1 + 32 || !name.StartsWith(prefix, StringComparison.Ordinal)
            || !DateTime.TryParseExact(name.AsSpan(prefix.Length, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _)
            || name[prefix.Length + 14] != '-' || !Guid.TryParseExact(name.AsSpan(prefix.Length + 15), "N", out _))
            throw new IOException("The database recovery marker is invalid.");

        string archive = Path.Combine(Path.GetDirectoryName(path)!, name);
        bool liveDatabase = QuarantineFileExists(path);
        if (QuarantineFileExists(archive))
        {
            if (!liveDatabase && JournalSuffixes.Any(suffix => QuarantineFileExists(path + suffix)))
                throw new IOException("Database recovery found journals without their database.");
            return archive;
        }

        if (!liveDatabase) throw new IOException("Database recovery could not find the original database.");
        foreach (string suffix in JournalSuffixes)
        {
            if (QuarantineFileExists(archive + suffix))
                File.Move(archive + suffix, path + suffix);
        }
        File.Delete(marker);
        return null;
    }

    private static bool QuarantineFileExists(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Database recovery found a directory or link where a file was expected.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private void Initialize()
    {
        Scalar("PRAGMA journal_mode=WAL;");
        Execute("PRAGMA synchronous=FULL;");

        if (Scalar("PRAGMA quick_check;") is not "ok")
            throw new SqliteException("Database integrity check failed.", 11);

        int version = Convert.ToInt32(Scalar("PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > EnvelopeSchemaVersion) throw new StoreTooNewException(version, EnvelopeSchemaVersion);
        if (version == EnvelopeSchemaVersion) { ReadEnvelopeKey(); return; }
        if (version == Migrations.Length) return;

        if (version > 0) BackupBeforeMigration(version);   // rollback = restore this copy next to the database
        using SqliteTransaction tx = _db.BeginTransaction();
        using SqliteCommand command = _db.CreateCommand();
        command.Transaction = tx;
        for (int v = version; v < Migrations.Length; v++)
        {
            command.CommandText = Migrations[v];
            command.ExecuteNonQuery();
            command.CommandText = $"PRAGMA user_version = {v + 1};";
            command.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private void BackupBeforeMigration(int version)
    {
        string backup = $"{_path}.bak-v{version}";
        if (File.Exists(backup)) backup += "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
        string temporary = backup + ".new-" + Guid.NewGuid().ToString("N");
        using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = temporary, Mode = SqliteOpenMode.ReadWrite, Pooling = false
            }.ToString()))
            {
                copy.Open();
                _db.BackupDatabase(copy);
            }
            File.Move(temporary, backup);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // jobs
    // Use exact SQLite identifiers so the ordered projection and ordinal constants
    // have a single source of truth. This enum is private to the storage adapter.
    private enum JobColumn
    {
        id = 0,
        kind = 1,
        source_url = 2,
        previous_urls = 3,
        file_name = 4,
        name_locked = 5,
        destination = 6,
        partial_path = 7,
        final_path = 8,
        pending_final_path = 9,
        total_bytes = 10,
        extents = 11,
        committed_bytes = 12,
        state = 13,
        reason = 14,
        message = 15,
        priority = 16,
        queue_order = 17,
        speed_limit = 18,
        created_utc = 19,
        updated_utc = 20,
        completed_utc = 21,
        retry_count = 22,
        next_retry_utc = 23,
        etag = 24,
        last_modified = 25,
        accepts_ranges = 26,
        identity_level = 27,
        content_type = 28,
        category = 29,
        referer = 30,
        user_agent = 31,
        expected_sha256 = 32,
        piece_map = 33,
        rescue_candidate = 34,
        rescue_mode = 35,
        sha256_verified = 36,
        unverified_resume = 37,
        non_resumable = 38,
        media_state = 39,
        generation = 40,
        original_page_url = 41,
        media_provider = 42,
        media_id = 43,
        media_quality = 44,
        media_thumbnail_url = 45,
        media_expires_at = 46,
        media_plan_json = 47,
        media_format_id = 48,
        media_output = 49,
        pending_conversion_bytes = 50,
        pending_conversion_digest = 51,
        browser_proof = 52,
        media_metadata_json = 53,
        published_sha256 = 54,
        partial_identity = 55,
        final_resource_identity = 56,
        published_file_identity = 57,
        pending_conversion_identity = 58,
        publication_copy_identity = 59,
        delivery_elapsed_ms = 60,
    }

    private static readonly string[] Columns = Enum.GetNames<JobColumn>();
    // Projection order and enum ordinals are fixed together. Names are allocated once,
    // rather than concatenating parameter names during every full job save.
    private static readonly string[] JobParameters = Columns.Select(static c => "$" + c).ToArray();

    private static readonly string UpsertSql =
        $"INSERT INTO jobs ({string.Join(',', Columns)}) VALUES ({string.Join(',', JobParameters)}) " +
        $"ON CONFLICT(id) DO UPDATE SET {string.Join(',', Columns.Skip(1).Select(c => $"{c}=excluded.{c}"))};";

    private const string UpsertSourceLookup = """
        INSERT INTO job_source_lookup(job_id,stamp) VALUES($id,$lookup)
        ON CONFLICT(job_id) DO UPDATE SET stamp=excluded.stamp WHERE stamp IS NOT excluded.stamp;
        """;

    /// <summary>
    /// Persist only the fields changed by CloneForCommit. The caller has already
    /// flushed the partial and holds the engine lock. The single UPDATE is a
    /// FULL-synchronous SQLite autocommit transaction, not a deferred write.
    /// Never recreate a missing row or overwrite a newer checkpoint.
    /// </summary>
    internal void SaveCheckpoint(DownloadJob job, long previousGeneration, bool mediaChanged)
    {
        lock (_gate) SaveCheckpointCore(job, previousGeneration, mediaChanged, null);
    }

    // Only flushed, independent jobs may enter this transaction. No caller
    // publishes extents or retires pending bytes until Commit returns.
    internal void SaveCheckpointBatch(IReadOnlyList<(DownloadJob Job, long PreviousGeneration)> batch,
        Action<int>? testBoundary = null)
    {
        if (batch.Count is < 1 or > CheckpointCoordinator.Capacity
            || batch.Select(x => x.Job.Id).Distinct().Count() != batch.Count)
            throw new ArgumentException("Expected a bounded batch of distinct jobs.", nameof(batch));
        lock (_gate)
        {
            using SqliteTransaction tx = _db.BeginTransaction();
            int written = 0;
            foreach (var item in batch)
            {
                SaveCheckpointCore(item.Job, item.PreviousGeneration, mediaChanged: false, tx);
                testBoundary?.Invoke(++written);
            }
            tx.Commit();
            testBoundary?.Invoke(-1);
        }
    }

    private void SaveCheckpointCore(DownloadJob job, long previousGeneration, bool mediaChanged, SqliteTransaction? tx)
    {
        if (job.Generation != checked(previousGeneration + 1))
            throw new ArgumentException("The checkpoint generation must advance by one.", nameof(job));
        SqliteCommand command = _checkpointCommand ??= CreateCheckpointCommand();
        command.Transaction = tx;
        try
        {
            command.Parameters["$id"].Value = job.Id.ToString("D");
            command.Parameters["$previous"].Value = previousGeneration;
            command.Parameters["$generation"].Value = job.Generation;
            command.Parameters["$total"].Value = (object?)job.TotalBytes ?? DBNull.Value;
            command.Parameters["$extents"].Value = job.Extents.Serialize();
            command.Parameters["$committed"].Value = job.Extents.TotalBytes;
            command.Parameters["$media_changed"].Value = mediaChanged ? 1 : 0;
            command.Parameters["$media"].Value = mediaChanged
                ? (object?)ProtectValue(job.MediaState, job.Id, ProtectedField.MediaState) ?? DBNull.Value : DBNull.Value;
            command.Parameters["$partial"].Value = (object?)job.PartialIdentity ?? DBNull.Value;
            command.Parameters["$updated"].Value = Iso(DateTime.UtcNow);
            if (command.ExecuteNonQuery() != 1)
                throw new SqliteException("The durable checkpoint row is missing or has a different generation.", 19);
        }
        finally { command.Transaction = null; }
    }

    private SqliteCommand CreateCheckpointCommand()
    {
        var command = _db.CreateCommand();
        command.CommandText = """
            UPDATE jobs SET total_bytes=$total, extents=$extents, committed_bytes=$committed,
                media_state=CASE WHEN $media_changed=1 THEN $media ELSE media_state END,
                generation=$generation, partial_identity=$partial, updated_utc=$updated
            WHERE id=$id AND generation=$previous;
            """;
        foreach (string name in new[] { "$id", "$extents", "$media", "$partial", "$updated" })
            command.Parameters.Add(name, SqliteType.Text);
        foreach (string name in new[] { "$previous", "$generation", "$total", "$committed", "$media_changed" })
            command.Parameters.Add(name, SqliteType.Integer);
        return command;
    }

    /// <summary>Durably writes the job and optional browser submission ID together.</summary>
    /// <summary>Durably claim a new partial without rewriting unrelated columns.</summary>
    internal void SavePartialIdentity(DownloadJob job, string identity)
    {
        lock (_gate)
        {
            if (_developmentTrace is not null)
            {
                var staged = job.CopyForUiMutation();
                staged.PartialIdentity = identity;
                Save(staged);
                return;
            }
            if (Execute("""
                UPDATE jobs SET partial_identity=$partial, updated_utc=$utc
                WHERE id=$id AND generation=$generation AND state=$state
                    AND partial_identity IS NULL AND committed_bytes=0 AND partial_path=$path;
                """, ("$partial", identity), ("$utc", Iso(DateTime.UtcNow)),
                ("$id", job.Id.ToString("D")), ("$generation", job.Generation),
                ("$state", (int)job.State), ("$path", job.PartialPath)) != 1)
                throw new SqliteException("The new partial's durable ownership row is missing or has changed.", 19);
        }
    }

    // Only the validated HTTP response metadata is persisted here. Do not
    // rewrite the source, credentials, media plans, extents or ownership.
    internal void SaveHttpResponseMetadata(DownloadJob current, DownloadJob staged)
    {
        if (current.Id != staged.Id || current.Kind != JobKind.Http || staged.State != JobState.Downloading)
            throw new ArgumentException("Expected a validated HTTP response transition.", nameof(staged));
        lock (_gate)
        {
            if (_developmentTrace is not null)
            {
                Save(staged);
                return;
            }
            if (Execute("""
                UPDATE jobs SET final_resource_identity=$resource, etag=$etag, last_modified=$modified,
                    identity_level=$identity, total_bytes=$total, non_resumable=$nonresumable,
                    accepts_ranges=$ranges, content_type=$type, file_name=$name, category=$category,
                    state=$state, reason=$reason, message=$message, updated_utc=$utc
                WHERE id=$id AND generation=$generation AND state=$previous
                    AND kind=$kind AND partial_identity IS $partial AND partial_path=$path;
                """, ("$resource", staged.FinalResourceIdentity), ("$etag", staged.ETag),
                ("$modified", staged.LastModified?.ToString("O", CultureInfo.InvariantCulture)),
                ("$identity", (int)staged.Identity), ("$total", staged.TotalBytes),
                ("$nonresumable", staged.NonResumable ? 1 : 0), ("$ranges", staged.AcceptsRanges ? 1 : 0),
                ("$type", staged.ContentType), ("$name", staged.FileName), ("$category", staged.Category),
                ("$state", (int)staged.State), ("$reason", staged.Reason), ("$message", staged.Message),
                ("$utc", Iso(DateTime.UtcNow)), ("$id", current.Id.ToString("D")),
                ("$generation", current.Generation), ("$previous", (int)current.State),
                ("$kind", (int)JobKind.Http), ("$partial", current.PartialIdentity),
                ("$path", current.PartialPath)) != 1)
                throw new SqliteException("The HTTP metadata row is missing or has changed.", 19);
        }
    }

    internal void SavePhase(DownloadJob job, JobState state)
    {
        lock (_gate)
        {
            // Keep the existing traced transition path when explicitly requested.
            if (_developmentTrace is not null)
            {
                var staged = job.CopyForUiMutation();
                staged.State = state;
                Save(staged);
                return;
            }

            // Fail closed on a missing or stale row. The engine serializes phase
            // changes and all generation updates under its ownership lock.
            if (Execute("""
                UPDATE jobs SET state=$state, updated_utc=$utc
                WHERE id=$id AND generation=$generation AND state=$previous;
                """, ("$state", (int)state), ("$utc", Iso(DateTime.UtcNow)),
                ("$id", job.Id.ToString("D")), ("$generation", job.Generation),
                ("$previous", (int)job.State)) != 1)
                throw new SqliteException("The phase row is missing or has changed.", 19);
        }
    }

    public void Save(DownloadJob job, string? submissionId = null, Guid? caseId = null, Guid? attemptId = null,
        string? addedDetail = null)
    {
        bool writingOptionalEvent = false;
        try { SaveCore(job, submissionId, caseId, attemptId, addedDetail, ref writingOptionalEvent); }
        catch (SqliteException) when (writingOptionalEvent)
        {
            // Diagnostics must not reject an otherwise valid admission. The failed
            // transaction is disposed before retrying only the durable job and receipt.
            SaveCore(job, submissionId, caseId, attemptId, null, ref writingOptionalEvent);
        }
    }

    private void SaveCore(DownloadJob job, string? submissionId, Guid? caseId, Guid? attemptId,
        string? addedDetail, ref bool writingOptionalEvent)
    {
        lock (_gate)
        {
            string storedSource = StoreSource(job);
            bool cacheSource = MayDeferSource(job) && IsStoredProtected(storedSource);
            if (cacheSource)
            {
                if (job.SourceLookup is { Length: 32 } previous)
                    job.SourceLookup = SourceLookup(job.Id, new Guid(previous.AsSpan(0, 16)), storedSource);
                else if (Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out var source))
                    job.SourceLookup = SourceLookup(job.Id, SourceKey(UrlPolicy.Normalize(source)), storedSource);
            }
            using SqliteTransaction tx = _db.BeginTransaction();
            bool traceTransition = false;
            if (_developmentTracePath is not null)
            {
                using var prior = _db.CreateCommand();
                prior.Transaction = tx;
                prior.CommandText = "SELECT state,reason,retry_count FROM jobs WHERE id=$j";
                prior.Parameters.AddWithValue("$j", job.Id.ToString("D"));
                using var previous = prior.ExecuteReader();
                traceTransition = !previous.Read() || previous.GetInt32(0) != (int)job.State
                    || previous.GetString(1) != job.Reason || previous.GetInt32(2) != job.RetryCount;
            }
            Guid? admissionEvent = null;
            using SqliteCommand command = _db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = UpsertSql;
            BindJob(command.Parameters, job, storedSource);
            command.ExecuteNonQuery();
            if (cacheSource && job.SourceLookup is { } lookup)
            {
                using var cache = _db.CreateCommand();
                cache.Transaction = tx;
                cache.CommandText = UpsertSourceLookup;
                cache.Parameters.AddWithValue("$id", job.Id.ToString("D"));
                cache.Parameters.AddWithValue("$lookup", lookup);
                cache.ExecuteNonQuery();
            }
            if (!string.IsNullOrEmpty(submissionId))
            {
                using SqliteCommand submitted = _db.CreateCommand();
                submitted.Transaction = tx;
                submitted.CommandText = "INSERT OR IGNORE INTO submissions(request_id, job_id, created_utc) VALUES($r,$j,$t);";
                submitted.Parameters.AddWithValue("$r", submissionId);
                submitted.Parameters.AddWithValue("$j", job.Id.ToString("D"));
                submitted.Parameters.AddWithValue("$t", Iso(DateTime.UtcNow));
                submitted.ExecuteNonQuery();
            }
            if (caseId is Guid c && attemptId is Guid a && c != Guid.Empty && a != Guid.Empty)
            {
                using SqliteCommand linked = _db.CreateCommand();
                linked.Transaction = tx;
                linked.CommandText = """
                    INSERT OR IGNORE INTO events(event_id,case_id,attempt_id,job_id,utc,kind,detail,outcome_code,outcome_stage,outcome_type)
                    VALUES($e,$c,$a,$j,$t,'native-acquisition','','job-created','native-admission','admitted');
                    """;
                // New jobs have a unique ID. The link and job survive or roll back together.
                byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"vesper-admission-v1:{c:D}:{a:D}:{job.Id:D}"));
                Guid eventId = new(hash.AsSpan(0, 16));
                linked.Parameters.AddWithValue("$e", eventId.ToString("D"));
                linked.Parameters.AddWithValue("$c", c.ToString("D"));
                linked.Parameters.AddWithValue("$a", a.ToString("D"));
                linked.Parameters.AddWithValue("$j", job.Id.ToString("D"));
                linked.Parameters.AddWithValue("$t", Iso(DateTime.UtcNow));
                if (linked.ExecuteNonQuery() > 0) admissionEvent = eventId;
            }
            DateTime? addedUtc = null;
            if (addedDetail is not null)
            {
                writingOptionalEvent = true;
                addedUtc = DateTime.UtcNow;
                using var added = _db.CreateCommand();
                added.Transaction = tx;
                added.CommandText = "INSERT INTO events(job_id, utc, kind, detail) VALUES($j,$t,'added',$d);";
                added.Parameters.AddWithValue("$j", job.Id.ToString("D"));
                added.Parameters.AddWithValue("$t", Iso(addedUtc.Value));
                added.Parameters.AddWithValue("$d", addedDetail);
                added.ExecuteNonQuery();
            }
            tx.Commit();
            writingOptionalEvent = false;
            if (admissionEvent.HasValue)
                TraceEvent(admissionEvent, caseId, attemptId, job.Id, DateTime.UtcNow, "native-acquisition", "", "job-created", "native-admission", "admitted");
            if (traceTransition)
            {
                string? host = Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out var uri) ? uri.Host : null;
                string detail = JsonSerializer.Serialize(new JobDiagnosticDetail(job.State.ToString(), job.Kind.ToString(), host,
                    job.Extents.TotalBytes, job.TotalBytes, job.RetryCount, job.Identity.ToString(), job.Message), DiagnosticJson.Default.JobDiagnosticDetail);
                TraceEvent(null, caseId, attemptId, job.Id, DateTime.UtcNow, "job-state", detail, job.Reason,
                    "native-state", AcquisitionTimelineEvent.NativeOutcome(job.State));
            }
            if (addedUtc is { } timestamp)
            {
                TraceEvent(null, null, null, job.Id, timestamp, "added", addedDetail!, null, null, null);
                try { TrimEvents(); }
                catch (SqliteException) { /* admission is already committed */ }
            }
            if (caseId.HasValue && attemptId.HasValue)
            {
                try { TrimEvents(); }
                catch (SqliteException) { /* admission is already committed */ }
            }
        }
    }

    /// <summary>
    /// Reorder existing jobs atomically. Only queue_order may change:
    /// a full-row save could overwrite a newer download checkpoint from another caller.
    /// Caller holds DownloadEngine._lock until the committed positions become live.
    /// </summary>
    public void SaveQueueOrders(IReadOnlyList<(Guid JobId, long Order)> changes)
    {
        if (changes.Count < 1 || changes.Select(c => c.JobId).Distinct().Count() != changes.Count)
            throw new ArgumentException("A queue update needs distinct existing jobs.", nameof(changes));

        lock (_gate)
        {
            using SqliteTransaction transaction = _db.BeginTransaction();
            using SqliteCommand update = _db.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE jobs SET queue_order=$order WHERE id=$id;";
            SqliteParameter order = update.Parameters.Add("$order", SqliteType.Integer);
            SqliteParameter id = update.Parameters.Add("$id", SqliteType.Text);
            foreach ((Guid jobId, long position) in changes)
            {
                order.Value = position;
                id.Value = jobId.ToString("D");
                if (update.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("A queue entry disappeared before its order could be saved.");
            }
            transaction.Commit();
        }
    }

    public IReadOnlyList<DownloadJob> LoadAll() => LoadAll(deferHistory: false);

    internal IReadOnlyList<DownloadJob> LoadAll(bool deferHistory)
    {
        lock (_gate)
        {
            using SqliteCommand command = _db.CreateCommand();
            bool hasLookups = deferHistory && SourceLookupExists();
            command.CommandText = hasLookups
                ? $"SELECT j.{string.Join(",j.", Columns)},c.stamp FROM jobs j LEFT JOIN job_source_lookup c ON c.job_id=j.id ORDER BY j.queue_order"
                : $"SELECT {string.Join(',', Columns)} FROM jobs ORDER BY queue_order";
            var jobs = new List<DownloadJob>();
            var backfill = new List<(DownloadJob Job, string Stored)>();
            var destinations = new HashSet<string>(StringComparer.Ordinal);
            if (hasLookups) EnsureSourceKey();
            using (SqliteDataReader reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    DownloadJob job = Read(reader);
                    if (destinations.TryGetValue(job.DestinationFolder, out string? destination))
                        job.DestinationFolder = destination;
                    else
                        destinations.Add(job.DestinationFolder);
                    string storedSource = reader.GetString((int)JobColumn.source_url);
                    var lookup = hasLookups ? reader.GetValue(Columns.Length) as byte[] : null;
                    if (lookup is { Length: 32 } && storedSource.Length <= 32_768
                        && MayDeferSource(job) && IsStoredProtected(storedSource)
                        && ValidSourceLookup(job.Id, lookup, storedSource))
                    {
                        if (_envelope is null) job.DeferSource(ProtectedMediaState.ParseCiphertext(storedSource));
                        else job.DeferSource(storedSource, _envelope);
                        job.SourceLookup = lookup;
                    }
                    else
                    {
                        job.SourceUrl = ReadProtectedValue(storedSource, job.Id, ProtectedField.Source) ?? "";
                        if (deferHistory && MayDeferSource(job) && IsStoredProtected(storedSource))
                            backfill.Add((job, storedSource));
                    }
                    jobs.Add(job);
                }
            }
            if (backfill.Count > 0)
            {
                EnsureSourceKey();
                using var tx = _db.BeginTransaction();
                using var update = _db.CreateCommand();
                update.Transaction = tx;
                update.CommandText = UpsertSourceLookup;
                var id = update.Parameters.Add("$id", SqliteType.Text);
                var value = update.Parameters.Add("$lookup", SqliteType.Blob);
                foreach (var (job, stored) in backfill)
                {
                    if (!Uri.TryCreate(job.SourceUrl, UriKind.Absolute, out var source)) continue;
                    job.SourceLookup = SourceLookup(job.Id, SourceKey(UrlPolicy.Normalize(source)), stored);
                    id.Value = job.Id.ToString("D");
                    value.Value = job.SourceLookup!;
                    update.ExecuteNonQuery();
                }
                tx.Commit();
            }
            return jobs;
        }
    }

    // These rows own no pending publication or browser transfer. A paused transfer with
    // committed bytes, a recovered partial or media state still goes through eager load.
    private static bool MayDeferSource(DownloadJob job) =>
        job.Kind == JobKind.Http && job.BrowserProof is null
        && job.PendingFinalPath is null && job.PendingConversionBytes is null && job.PublicationCopyIdentity is null
        && job.OriginalPageUrl is null && job.MediaProvider is null && job.MediaState is null && job.MediaPlanJson is null
        && !DownloadEngine.IsCleanupPending(job.State, job.Reason)
        && (job.State is JobState.Completed or JobState.Cancelled
            || job.State == JobState.Paused && job.Generation == 0 && job.Extents.IsEmpty
                && job.PartialIdentity is null && job.FinalResourceIdentity is null && job.FinalPath is null
                && job.NextRetryUtc is null && job.RetryCount == 0);

    internal Guid SourceKey(string normalizedUrl)
    {
        EnsureSourceKey();
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_sourceKey!, Encoding.UTF8.GetBytes("url\0" + normalizedUrl), hash);
        return new Guid(hash[..16]);
    }

    // Authenticate the stored URL and lookup together. An edited row is read by the
    // existing DPAPI path instead of silently trusting a stale duplicate key.
    private byte[] SourceLookup(Guid id, Guid fingerprint, string storedSource)
    {
        byte[] lookup = new byte[32];
        fingerprint.TryWriteBytes(lookup.AsSpan(0, 16));
        SignSourceLookup(id, lookup.AsSpan(0, 16), storedSource, lookup.AsSpan(16));
        return lookup;
    }

    private bool ValidSourceLookup(Guid id, byte[] lookup, string storedSource)
    {
        Span<byte> expected = stackalloc byte[16];
        SignSourceLookup(id, lookup.AsSpan(0, 16), storedSource, expected);
        return CryptographicOperations.FixedTimeEquals(lookup.AsSpan(16), expected);
    }

    private void SignSourceLookup(Guid id, ReadOnlySpan<byte> fingerprint, string storedSource, Span<byte> destination)
    {
        int length = 33 + Encoding.UTF8.GetByteCount(storedSource);
        Span<byte> input = length <= 512 ? stackalloc byte[length] : new byte[length];
        input[0] = 1;
        id.TryWriteBytes(input[1..17]);
        fingerprint.CopyTo(input[17..33]);
        Encoding.UTF8.GetBytes(storedSource, input[33..]);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_sourceKey!, input, hash);
        hash[..16].CopyTo(destination);
    }

    private void EnsureSourceKey()
    {
        if (_sourceKey is not null) return;
        lock (_gate)
        {
            if (_sourceKey is not null) return;
            using var command = _db.CreateCommand();
            // Healthy lookup metadata requires no write transaction.
            // Missing or invalid metadata is rechecked under the write lock.
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('source_lookup_key','job_source_lookup');";
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 2)
            {
                byte[]? existing = ReadSourceKey(command);
                if (existing is { Length: 32 }) { _sourceKey = existing; return; }
            }
            using var transaction = _db.BeginTransaction();
            command.Transaction = transaction;
            // Derived data. Keep the job schema version unchanged so an older preview can reopen it.
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS source_lookup_key (id INTEGER PRIMARY KEY CHECK (id = 1), protected_key TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS job_source_lookup (job_id TEXT PRIMARY KEY, stamp BLOB NOT NULL);
                """;
            command.ExecuteNonQuery();
            byte[]? key = ReadSourceKey(command);
            if (key is not { Length: 32 })
            {
                key = RandomNumberGenerator.GetBytes(32);
                command.CommandText = """
                    INSERT INTO source_lookup_key VALUES(1,$key)
                    ON CONFLICT(id) DO UPDATE SET protected_key=excluded.protected_key;
                    """;
                command.Parameters.AddWithValue("$key", ProtectedMediaState.Protect(Convert.ToBase64String(key))!);
                command.ExecuteNonQuery();
            }
            transaction.Commit();
            _sourceKey = key;
        }
    }

    private static byte[]? ReadSourceKey(SqliteCommand command)
    {
        command.CommandText = "SELECT protected_key FROM source_lookup_key WHERE id=1;";
        var stored = command.ExecuteScalar() as string;
        if (stored is null || OperatingSystem.IsWindows() && !ProtectedMediaState.IsProtected(stored)) return null;
        try { return Convert.FromBase64String(ProtectedMediaState.Unprotect(stored)!); }
        catch (FormatException) { return null; }
        catch (CryptographicException) { return null; }
    }

    private bool SourceLookupExists()
    {
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='job_source_lookup';";
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Removing a job and its browser request claim is one SQLite transaction.</summary>
    public void Delete(Guid id)
    {
        lock (_gate)
        {
            bool hasLookups = _sourceKey is not null || SourceLookupExists();
            using SqliteTransaction tx = _db.BeginTransaction();
            using SqliteCommand command = _db.CreateCommand();
            command.Transaction = tx;
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            command.CommandText = "DELETE FROM submissions WHERE job_id=$id;";
            command.ExecuteNonQuery();
            command.CommandText = hasLookups
                ? "DELETE FROM job_source_lookup WHERE job_id=$id; DELETE FROM jobs WHERE id=$id;"
                : "DELETE FROM jobs WHERE id=$id;";
            command.ExecuteNonQuery();
            tx.Commit();
        }
    }

    private void BindJob(SqliteParameterCollection parameters, DownloadJob j, string storedSource)
    {
        void Set(JobColumn column, object? value) => parameters.AddWithValue(JobParameters[(int)column], value ?? DBNull.Value);
        Set(JobColumn.id, j.Id.ToString("D"));
        Set(JobColumn.kind, (int)j.Kind);
        Set(JobColumn.source_url, storedSource);
        Set(JobColumn.previous_urls, ProtectValue(j.PreviousUrls, j.Id, ProtectedField.PreviousUrls));
        Set(JobColumn.file_name, j.FileName);
        Set(JobColumn.name_locked, j.NameLocked ? 1 : 0);
        Set(JobColumn.destination, j.DestinationFolder);
        Set(JobColumn.partial_path, j.PartialPath);
        Set(JobColumn.final_path, j.FinalPath);
        Set(JobColumn.pending_final_path, j.PendingFinalPath);
        Set(JobColumn.total_bytes, j.TotalBytes);
        Set(JobColumn.extents, j.Extents.Serialize());
        Set(JobColumn.committed_bytes, j.Extents.TotalBytes);
        Set(JobColumn.state, (int)j.State);
        Set(JobColumn.reason, j.Reason);
        Set(JobColumn.message, j.Message);
        Set(JobColumn.priority, (int)j.Priority);
        Set(JobColumn.queue_order, j.QueueOrder);
        Set(JobColumn.speed_limit, j.SpeedLimitBytes);
        Set(JobColumn.created_utc, Iso(j.CreatedUtc));
        Set(JobColumn.updated_utc, Iso(DateTime.UtcNow));
        Set(JobColumn.completed_utc, j.CompletedUtc is { } c ? Iso(c) : null);
        Set(JobColumn.retry_count, j.RetryCount);
        Set(JobColumn.next_retry_utc, j.NextRetryUtc is { } n ? Iso(n) : null);
        Set(JobColumn.etag, j.ETag);
        Set(JobColumn.last_modified, j.LastModified?.ToString("O", CultureInfo.InvariantCulture));
        Set(JobColumn.accepts_ranges, j.AcceptsRanges ? 1 : 0);
        Set(JobColumn.identity_level, (int)j.Identity);
        Set(JobColumn.content_type, j.ContentType);
        Set(JobColumn.category, j.Category);
        Set(JobColumn.referer, ProtectValue(j.Referer, j.Id, ProtectedField.Referer));
        Set(JobColumn.user_agent, j.UserAgent);
        Set(JobColumn.expected_sha256, j.ExpectedSha256);
        Set(JobColumn.piece_map, j.PieceMapJson);
        Set(JobColumn.rescue_candidate, j.RescueCandidate ? 1 : 0);
        Set(JobColumn.rescue_mode, (int)j.RescueMode);
        Set(JobColumn.sha256_verified, j.Sha256Verified ? 1 : 0);
        Set(JobColumn.unverified_resume, j.UnverifiedResumeApproved ? 1 : 0);
        Set(JobColumn.non_resumable, j.NonResumable ? 1 : 0);
        Set(JobColumn.media_state, ProtectValue(j.MediaState, j.Id, ProtectedField.MediaState));
        Set(JobColumn.media_plan_json, ProtectValue(j.MediaPlanJson, j.Id, ProtectedField.MediaPlan));
        Set(JobColumn.media_format_id, j.MediaFormatId);
        Set(JobColumn.media_output, (int)j.Output);
        Set(JobColumn.pending_conversion_bytes, j.PendingConversionBytes);
        Set(JobColumn.pending_conversion_digest, j.PendingConversionDigest);
        Set(JobColumn.pending_conversion_identity, j.PendingConversionIdentity);
        Set(JobColumn.publication_copy_identity, j.PublicationCopyIdentity);
        Set(JobColumn.published_sha256, j.PublishedSha256);
        Set(JobColumn.delivery_elapsed_ms, j.DeliveryElapsedMilliseconds);
        Set(JobColumn.partial_identity, j.PartialIdentity);
        Set(JobColumn.final_resource_identity, j.FinalResourceIdentity);
        Set(JobColumn.published_file_identity, j.PublishedFileIdentity);
        Set(JobColumn.browser_proof, j.BrowserProof is null ? null : JsonSerializer.Serialize(j.BrowserProof, EngineStateJson.Default.BrowserTransferProof));
        Set(JobColumn.media_metadata_json, ProtectValue(j.MediaMetadataJson, j.Id, ProtectedField.MediaMetadata));
        Set(JobColumn.generation, j.Generation);
        Set(JobColumn.original_page_url, ProtectValue(j.OriginalPageUrl, j.Id, ProtectedField.OriginalPage));
        Set(JobColumn.media_provider, j.MediaProvider);
        Set(JobColumn.media_id, j.MediaId);
        Set(JobColumn.media_quality, j.MediaQuality);
        Set(JobColumn.media_thumbnail_url, ProtectValue(j.MediaThumbnailUrl, j.Id, ProtectedField.Thumbnail));
        Set(JobColumn.media_expires_at, j.MediaExpiresAt?.ToString("O", CultureInfo.InvariantCulture));
    }

    private DownloadJob Read(SqliteDataReader r)
    {
        string Str(JobColumn c) => NStr(c) ?? "";
        string? NStr(JobColumn c) { int i = (int)c; return r.IsDBNull(i) ? null : r.GetString(i); }
        long Int(JobColumn c) => NInt(c) ?? 0;
        long? NInt(JobColumn c) { int i = (int)c; return r.IsDBNull(i) ? null : r.GetInt64(i); }
        DateTime? Date(JobColumn c) => NStr(c) is { } s ? DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime() : null;

        Guid id = Guid.Parse(Str(JobColumn.id));
        ExtentSet.TryParse(Str(JobColumn.extents), out ExtentSet extents);   // an unparsable value yields an empty set: nothing is trusted
        return new DownloadJob
        {
            Id = id,
            Kind = (JobKind)Int(JobColumn.kind),
            PreviousUrls = ReadProtectedValue(Str(JobColumn.previous_urls), id, ProtectedField.PreviousUrls) ?? "",
            FileName = Str(JobColumn.file_name),
            NameLocked = Int(JobColumn.name_locked) != 0,
            DestinationFolder = Str(JobColumn.destination),
            PartialPath = Str(JobColumn.partial_path),
            FinalPath = NStr(JobColumn.final_path),
            PendingFinalPath = NStr(JobColumn.pending_final_path),
            PendingConversionBytes = NInt(JobColumn.pending_conversion_bytes),
            PendingConversionDigest = NStr(JobColumn.pending_conversion_digest),
            PendingConversionIdentity = NStr(JobColumn.pending_conversion_identity),
            PublicationCopyIdentity = NStr(JobColumn.publication_copy_identity),
            PublishedSha256 = NStr(JobColumn.published_sha256),
            PartialIdentity = NStr(JobColumn.partial_identity),
            FinalResourceIdentity = NStr(JobColumn.final_resource_identity),
            PublishedFileIdentity = NStr(JobColumn.published_file_identity),
            BrowserProof = NStr(JobColumn.browser_proof) is { } proof ? JsonSerializer.Deserialize(proof, EngineStateJson.Default.BrowserTransferProof) : null,
            TotalBytes = NInt(JobColumn.total_bytes),
            Extents = extents,
            State = (JobState)Int(JobColumn.state),
            Reason = Str(JobColumn.reason),
            Message = Str(JobColumn.message),
            Priority = (JobPriority)Int(JobColumn.priority),
            QueueOrder = Int(JobColumn.queue_order),
            SpeedLimitBytes = Int(JobColumn.speed_limit),
            CreatedUtc = Date(JobColumn.created_utc) ?? DateTime.UtcNow,
            UpdatedUtc = Date(JobColumn.updated_utc) ?? DateTime.UtcNow,
            CompletedUtc = Date(JobColumn.completed_utc),
            DeliveryElapsedMilliseconds = NInt(JobColumn.delivery_elapsed_ms),
            RetryCount = (int)Int(JobColumn.retry_count),
            NextRetryUtc = Date(JobColumn.next_retry_utc),
            ETag = NStr(JobColumn.etag),
            LastModified = NStr(JobColumn.last_modified) is { } lm ? DateTimeOffset.Parse(lm, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null,
            AcceptsRanges = Int(JobColumn.accepts_ranges) != 0,
            Identity = (IdentityLevel)Int(JobColumn.identity_level),
            ContentType = NStr(JobColumn.content_type),
            Category = Str(JobColumn.category),
            Referer = ReadProtectedValue(NStr(JobColumn.referer), id, ProtectedField.Referer),
            UserAgent = NStr(JobColumn.user_agent),
            ExpectedSha256 = NStr(JobColumn.expected_sha256),
            PieceMapJson = NStr(JobColumn.piece_map),
            RescueCandidate = Int(JobColumn.rescue_candidate) != 0,
            RescueMode = (RescueMode)Int(JobColumn.rescue_mode),
            Sha256Verified = Int(JobColumn.sha256_verified) != 0,
            UnverifiedResumeApproved = Int(JobColumn.unverified_resume) != 0,
            NonResumable = Int(JobColumn.non_resumable) != 0,
            MediaState = ReadProtectedValue(NStr(JobColumn.media_state), id, ProtectedField.MediaState),
            MediaPlanJson = ReadProtectedValue(NStr(JobColumn.media_plan_json), id, ProtectedField.MediaPlan),
            MediaMetadataJson = ReadProtectedValue(NStr(JobColumn.media_metadata_json), id, ProtectedField.MediaMetadata),
            MediaFormatId = NStr(JobColumn.media_format_id),
            Output = (MediaOutput)Int(JobColumn.media_output),
            Generation = Int(JobColumn.generation),
            OriginalPageUrl = ReadProtectedValue(NStr(JobColumn.original_page_url), id, ProtectedField.OriginalPage),
            MediaProvider = NStr(JobColumn.media_provider),
            MediaId = NStr(JobColumn.media_id),
            MediaQuality = NStr(JobColumn.media_quality),
            MediaThumbnailUrl = ReadProtectedValue(NStr(JobColumn.media_thumbnail_url), id, ProtectedField.Thumbnail),
            MediaExpiresAt = NStr(JobColumn.media_expires_at) is { } expiry ? DateTimeOffset.Parse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind) : null
        };
    }

    // idempotent browser submissions
    public bool TryGetSubmission(string requestId, out Guid jobId)
    {
        lock (_gate)
        {
            using SqliteCommand command = _db.CreateCommand();
            command.CommandText = "SELECT job_id FROM submissions WHERE request_id=$r";
            command.Parameters.AddWithValue("$r", requestId);
            object? value = command.ExecuteScalar();
            jobId = value is string s ? Guid.Parse(s) : Guid.Empty;
            return value is not null;
        }
    }

    // New jobs use Save(job, submissionId); adoption can claim an existing job separately.
    public void RecordSubmission(string requestId, Guid jobId)
    {
        lock (_gate)
            Execute("INSERT OR IGNORE INTO submissions(request_id, job_id, created_utc) VALUES($r,$j,$t);",
                ("$r", requestId), ("$j", jobId.ToString("D")), ("$t", Iso(DateTime.UtcNow)));
    }

    // bounded event log (privacy: callers pass redacted text)
    public void LogEvent(Guid? jobId, string kind, string detail, DateTime? utc = null, bool once = false,
        string? code = null, string? stage = null, string? outcome = null)
    {
        lock (_gate)
        {
            const string insert = "INSERT INTO events(job_id, utc, kind, detail, outcome_code, outcome_stage, outcome_type) SELECT $j,$t,$k,$d,$oc,$os,$ot";
            const string onceOnly = " WHERE NOT EXISTS (SELECT 1 FROM events WHERE job_id=$j AND kind=$k)";
            DateTime timestamp = utc ?? DateTime.UtcNow;
            int changed = Execute(insert + (once ? onceOnly : ""), ("$j", jobId?.ToString("D")), ("$t", Iso(timestamp)),
                ("$k", kind), ("$d", detail), ("$oc", code), ("$os", stage), ("$ot", outcome));
            if (changed > 0) TraceEvent(null, null, null, jobId, timestamp, kind, detail, code, stage, outcome);
            TrimEvents();
        }
    }

    // Preserve legacy diagnostic deduplication on upgrade. New rows keep the
    // event ID distinct from the actual native job and acquisition case.
    public void LogBrowserEvent(Guid eventId, Guid? caseId, Guid? attemptId, Guid? jobId,
        string kind, string detail, DateTime utc, string? code = null, string? stage = null, string? outcome = null)
    {
        lock (_gate)
        {
            int changed = Execute("""
                INSERT OR IGNORE INTO events(event_id, case_id, attempt_id, job_id, utc, kind, detail, outcome_code, outcome_stage, outcome_type)
                SELECT $e,$c,$a,$j,$t,$k,$d,$oc,$os,$ot
                WHERE NOT EXISTS (SELECT 1 FROM events WHERE event_id IS NULL AND job_id=$e AND kind=$k);
                """,
                ("$e", eventId.ToString("D")), ("$c", caseId?.ToString("D")), ("$a", attemptId?.ToString("D")),
                ("$j", jobId?.ToString("D")), ("$t", Iso(utc)), ("$k", kind), ("$d", detail), ("$oc", code), ("$os", stage), ("$ot", outcome));
            if (changed > 0) TraceEvent(eventId, caseId, attemptId, jobId, utc, kind, detail, code, stage, outcome);
            TrimEvents();
        }
    }

    private void TrimEvents()
    {
        if (++_eventsSinceTrim < 200) return;
        _eventsSinceTrim = 0;
        Execute("DELETE FROM events WHERE id <= (SELECT MAX(id) FROM events) - 5000;");
    }

    public IReadOnlyList<AcquisitionTimelineEvent> ReadCaseEvents(Guid? caseId, int max)
    {
        lock (_gate)
        {
            using SqliteCommand command = _db.CreateCommand();
            command.CommandText = """
                SELECT event_id, case_id, attempt_id, job_id, utc, kind, detail, outcome_code, outcome_stage, outcome_type FROM events
                WHERE (case_id IS NOT NULL AND ($c IS NULL OR case_id=$c))
                    OR (case_id IS NULL AND event_id IS NULL AND job_id IN
                        (SELECT job_id FROM events WHERE case_id IS NOT NULL
                            AND ($c IS NULL OR case_id=$c) AND job_id IS NOT NULL))
                ORDER BY utc DESC, id DESC LIMIT $n;
                """;
            command.Parameters.AddWithValue("$c", (object?)caseId?.ToString("D") ?? DBNull.Value);
            command.Parameters.AddWithValue("$n", Math.Clamp(max, 1, 5200));
            using SqliteDataReader reader = command.ExecuteReader();
            var rows = new List<AcquisitionTimelineEvent>();
            while (reader.Read())
            {
                Guid? Id(int index) => !reader.IsDBNull(index) && Guid.TryParse(reader.GetString(index), out Guid id) ? id : null;
                string? Field(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
                rows.Add(new(Id(0), Id(1), Id(2), Id(3), reader.GetString(4), reader.GetString(5), reader.GetString(6), Field(7), Field(8), Field(9)));
            }
            rows.Reverse();
            return rows;
        }
    }

    public IReadOnlyList<string> ReadEvents(int max = 1000)
    {
        lock (_gate)
        {
            using SqliteCommand command = _db.CreateCommand();
            command.CommandText = "SELECT utc, kind, job_id, detail FROM events ORDER BY id DESC LIMIT $n";
            command.Parameters.AddWithValue("$n", max);
            using SqliteDataReader reader = command.ExecuteReader();
            var lines = new List<string>();
            while (reader.Read())
                lines.Add($"{reader.GetString(0)}  {reader.GetString(1),-12} {(reader.IsDBNull(2) ? "-" : reader.GetString(2)[..8])}  {reader.GetString(3)}");
            lines.Reverse();
            return lines;
        }
    }

    // helpers
    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private int Execute(string sql, params (string, object?)[] args)
    {
        using SqliteCommand command = _db.CreateCommand();
        command.CommandText = sql;
        foreach ((string name, object? value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private object? Scalar(string sql)
    {
        using SqliteCommand command = _db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        DevelopmentTraceWriter? trace;
        lock (_gate)
        {
            trace = _developmentTrace;
            _developmentTrace = null;
            _checkpointCommand?.Dispose();
            _checkpointCommand = null;
            _db.Dispose();
            // Deferred history snapshots may outlive this store. Drop our
            // reference; the envelope owner clears the key on collection.
            _envelope = null;
            if (_sourceKey is not null) CryptographicOperations.ZeroMemory(_sourceKey);
            _sourceKey = null;
        }
        trace?.Dispose();
    }
}
