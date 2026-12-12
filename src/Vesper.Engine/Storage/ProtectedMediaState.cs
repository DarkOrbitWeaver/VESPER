using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Vesper.Security;

namespace Vesper.Engine;

internal sealed class ProtectedSource : Lazy<string>
{
    private readonly byte[]? _ciphertext;
    private string? _stored;
    internal ProtectedEnvelope? Envelope { get; }
    internal Guid JobId { get; }

    internal ProtectedSource(byte[] ciphertext) : base(() => ProtectedMediaState.UnprotectCiphertext((byte[])ciphertext.Clone()))
        => _ciphertext = ciphertext;

    internal ProtectedSource(string stored, ProtectedEnvelope envelope, Guid jobId)
        : base(() => envelope.Unprotect(stored, jobId, ProtectedField.Source)!)
    {
        _stored = stored;
        Envelope = envelope;
        JobId = jobId;
    }

    internal string Stored => _stored ??= ProtectedMediaState.FormatCiphertext(_ciphertext!);
}

/// <summary>
/// Current-user Windows DPAPI at rest. No new packages, keys, service, prompts or cookie persistence.
/// Legacy plaintext remains readable. Protected data from another Windows account fails explicitly, never
/// masquerading as a corrupt SQLite database. Non-Windows engine/test tooling has no DPAPI and stores plaintext.
/// </summary>
internal static class ProtectedMediaState
{
    private const string Prefix = "vesper-dpapi:1:";
    private const int MaximumBytes = 48 * 1024 * 1024;
    private sealed record CipherText(string Value);
    private static readonly ConditionalWeakTable<string, CipherText> Cache = new();

    internal static bool IsProtected(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    internal static string? Protect(string? value)
    {
        if (string.IsNullOrEmpty(value) || !OperatingSystem.IsWindows()) return value;
        // Plans are immutable and reused by checkpoint clones. Do not re-encrypt a large plan on every commit.
        return Cache.GetValue(value, key => new CipherText(FormatCiphertext(Transform(Encoding.UTF8.GetBytes(key), protect: true)))).Value;
    }

    internal static string? Unprotect(string? value)
    {
        if (value is not null && ProtectedEnvelope.IsEnvelope(value))
            throw new CryptographicException("An authenticated envelope requires its versioned database key.");
        return value is not null && IsProtected(value) ? UnprotectCiphertext(ParseCiphertext(value)) : value;
    }

    internal static string FormatCiphertext(byte[] bytes) => Prefix + Convert.ToBase64String(bytes);

    internal static byte[] ParseCiphertext(string value)
    {
        if (!OperatingSystem.IsWindows())
            throw new CryptographicException("This media state is protected by Windows DPAPI. Open it using the original Windows account; the database was left untouched.");

        ReadOnlySpan<char> encoded = value.AsSpan(Prefix.Length);
        if (encoded.Length > ((MaximumBytes + 2) / 3) * 4)
            throw new CryptographicException("Media state exceeds the protected-storage limit.");
        if (encoded.Length >= 4 && encoded.Length % 4 == 0)
        {
            int padding = encoded[^1] == '=' ? encoded[^2] == '=' ? 2 : 1 : 0;
            byte[] decoded = new byte[encoded.Length / 4 * 3 - padding];
            if (Convert.TryFromBase64Chars(encoded, decoded, out int written) && written == decoded.Length)
                return decoded;
        }

        try { return Convert.FromBase64String(encoded.ToString()); }
        catch (FormatException ex) { throw new CryptographicException("The protected media state is malformed; the database was left untouched.", ex); }
    }

    internal static string UnprotectCiphertext(byte[] bytes)
    {
        byte[] plaintext = Transform(bytes, protect: false);
        try { return Encoding.UTF8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private const string KeyPrefix = "vesper-key:1:";
    internal static string WrapEnvelopeKey(byte[] key)
    {
        if (!OperatingSystem.IsWindows() || key.Length != 32)
            throw new CryptographicException("Envelope key requires Windows current-user DPAPI.");
        return KeyPrefix + Convert.ToBase64String(Transform((byte[])key.Clone(), true, "VESPER/database-key/v1"));
    }

    internal static byte[] UnwrapEnvelopeKey(string stored)
    {
        if (!OperatingSystem.IsWindows() || !stored.StartsWith(KeyPrefix, StringComparison.Ordinal) || stored.Length > 8192)
            throw new CryptographicException("The database encryption key is unavailable or malformed.");
        byte[] wrapped;
        try { wrapped = Convert.FromBase64String(stored[KeyPrefix.Length..]); }
        catch (FormatException ex) { throw new CryptographicException("The database encryption key is malformed.", ex); }
        return Transform(wrapped, false, "VESPER/database-key/v1");
    }

    private static byte[] Transform(byte[] input, bool protect, string purpose = "VESPER/media-state/v1")
    {
        using var timing = ProcessingTiming.Measure(Guid.Empty,
            protect ? ProcessingPhase.ProtectState : ProcessingPhase.UnprotectState);
        return CurrentUserDataProtection.Transform(input, protect, purpose, MaximumBytes);
    }
}
