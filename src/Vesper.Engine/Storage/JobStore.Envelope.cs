using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Vesper.Engine;

public sealed partial class JobStore
{
    // SchemaVersion remains the default legacy format while this is qualified.
    // Once upgraded, reopening never silently downgrades the encrypted database.
    internal const int EnvelopeSchemaVersion = 15;
    private const string KeyCheckText = "VESPER database envelope key v1";
    private ProtectedEnvelope? _envelope;

    private static readonly (string Column, ProtectedField Field)[] EnvelopeFields =
    [
        ("source_url", ProtectedField.Source),
        ("previous_urls", ProtectedField.PreviousUrls),
        ("referer", ProtectedField.Referer),
        ("media_state", ProtectedField.MediaState),
        ("media_plan_json", ProtectedField.MediaPlan),
        ("media_metadata_json", ProtectedField.MediaMetadata),
        ("original_page_url", ProtectedField.OriginalPage),
        ("media_thumbnail_url", ProtectedField.Thumbnail)
    ];

    private string? ProtectValue(string? value, Guid id, ProtectedField field)
        => _envelope is null ? ProtectedMediaState.Protect(value) : _envelope.Protect(value, id, field);

    private string? ReadProtectedValue(string? value, Guid id, ProtectedField field)
        => _envelope is null ? ProtectedMediaState.Unprotect(value) : _envelope.Unprotect(value, id, field);

    private bool IsStoredProtected(string value)
        => _envelope is null ? ProtectedMediaState.IsProtected(value) : ProtectedEnvelope.IsEnvelope(value);

    private string StoreSource(DownloadJob job)
    {
        if (job.DeferredSource is { } source && ReferenceEquals(source.Envelope, _envelope)
            && (_envelope is null || source.JobId == job.Id))
            return source.Stored;
        return ProtectValue(job.SourceUrl, job.Id, ProtectedField.Source) ?? "";
    }

    private void ReadEnvelopeKey()
    {
        if (!OperatingSystem.IsWindows())
            throw new CryptographicException("This database requires the original Windows account's encryption key.");
        using var command = _db.CreateCommand();
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='database_envelope_key';";
        if (command.ExecuteScalar() is null)
            throw new CryptographicException("The database encryption key table is missing. Restore a known-good backup.");
        command.CommandText = "SELECT wrapped_key,key_check FROM database_envelope_key WHERE id=1;";
        using var row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.IsDBNull(1))
            throw new CryptographicException("The database encryption key is missing. Restore a known-good backup.");
        byte[] key = ProtectedMediaState.UnwrapEnvelopeKey(row.GetString(0));
        try
        {
            var envelope = new ProtectedEnvelope(key);
            if (envelope.Unprotect(row.GetString(1), Guid.Empty, ProtectedField.KeyCheck) != KeyCheckText)
                throw new CryptographicException("The database encryption key check failed.");
            _envelope = envelope;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private void UpgradeToEnvelope()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The envelope candidate requires Windows current-user DPAPI.");

        // Preserve the exact old data format (including committed WAL pages).
        BackupBeforeMigration(SchemaVersion);
        using SqliteTransaction tx = _db.BeginTransaction();
        using var command = _db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "PRAGMA user_version;";
        int version = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version == EnvelopeSchemaVersion)
        {
            tx.Commit();
            ReadEnvelopeKey();
            return;
        }
        if (version != SchemaVersion)
            throw new InvalidOperationException("The database schema changed before envelope migration.");

        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var envelope = new ProtectedEnvelope(key);
            command.CommandText = """
                CREATE TABLE database_envelope_key(
                    id INTEGER PRIMARY KEY CHECK(id=1), wrapped_key TEXT NOT NULL, key_check TEXT NOT NULL);
                INSERT INTO database_envelope_key VALUES(1,$key,$check);
                """;
            command.Parameters.AddWithValue("$key", ProtectedMediaState.WrapEnvelopeKey(key));
            command.Parameters.AddWithValue("$check", envelope.Protect(KeyCheckText, Guid.Empty, ProtectedField.KeyCheck)!);
            command.ExecuteNonQuery();
            command.Parameters.Clear();

            // Stream by primary key, retaining at most one row's protected
            // fields. Close the reader before issuing the update on this
            // connection. All ciphertext and the key/schema commit together.
            using var select = _db.CreateCommand();
            select.Transaction = tx;
            select.CommandText = "SELECT id," + string.Join(',', EnvelopeFields.Select(x => x.Column))
                + " FROM jobs WHERE id > $after ORDER BY id LIMIT 1;";
            var after = select.Parameters.Add("$after", SqliteType.Text);
            after.Value = "";
            using var update = _db.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE jobs SET " + string.Join(',', EnvelopeFields.Select(x => x.Column + "=$" + x.Column))
                + " WHERE id=$id;";
            var idParameter = update.Parameters.Add("$id", SqliteType.Text);
            foreach (var field in EnvelopeFields) update.Parameters.Add("$" + field.Column, SqliteType.Text);
            while (true)
            {
                string idText;
                using (var row = select.ExecuteReader())
                {
                    if (!row.Read()) break;
                    idText = row.GetString(0);
                    Guid id = Guid.Parse(idText);
                    for (int i = 0; i < EnvelopeFields.Length; i++)
                    {
                        var field = EnvelopeFields[i];
                        string? legacy = row.IsDBNull(i + 1) ? null : row.GetString(i + 1);
                        string? plain = ProtectedMediaState.Unprotect(legacy);
                        update.Parameters["$" + field.Column].Value =
                            (object?)envelope.Protect(plain, id, field.Field) ?? DBNull.Value;
                    }
                }
                idParameter.Value = idText;
                if (update.ExecuteNonQuery() != 1)
                    throw new InvalidOperationException("A row disappeared during protected storage migration.");
                after.Value = idText;
            }

            // Lookup stamps authenticate the old ciphertext. They are derived
            // data and must be rebuilt from the newly encrypted rows on load.
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='job_source_lookup';";
            if (command.ExecuteScalar() is not null)
            {
                command.CommandText = "DELETE FROM job_source_lookup;";
                command.ExecuteNonQuery();
            }
            command.CommandText = "PRAGMA user_version = 15;";
            command.ExecuteNonQuery();
            tx.Commit();
            _envelope = envelope;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }
}
