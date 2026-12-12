using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Vesper.Engine;

// Persisted identifiers, NOT JobColumn ordinals. Never renumber or reuse.
internal enum ProtectedField : byte
{
    Source = 1, PreviousUrls = 2, Referer = 3, MediaState = 4,
    MediaPlan = 5, MediaMetadata = 6, OriginalPage = 7, Thumbnail = 8,
    KeyCheck = 255
}

/// <summary>Per-database AES-256-GCM envelope. Row and field binding prevents
/// swapping authenticated nonempty values between jobs or columns.
/// The key owner remains alive while lazy sources reference it.
/// This does not authenticate the entire database or prevent rollback.</summary>
internal sealed class ProtectedEnvelope
{
    internal const string Prefix = "vesper-aesgcm:1:";
    internal const int MaximumBytes = 48 * 1024 * 1024;
    private const int NonceBytes = 12, TagBytes = 16, Overhead = NonceBytes + TagBytes;
    private readonly byte[] _key;
    private readonly ConditionalWeakTable<string, Cached> _cache = new();

    private sealed class Cached
    {
        internal Guid Job;
        internal ProtectedField Field;
        internal string? Ciphertext;
    }

    // Takes ownership of the supplied array.
    internal ProtectedEnvelope(byte[] key)
    {
        if (key.Length != 32)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("Invalid envelope key length.");
        }
        _key = key;
    }

    ~ProtectedEnvelope() => CryptographicOperations.ZeroMemory(_key);

    internal static bool IsEnvelope(string value) => value.StartsWith(Prefix, StringComparison.Ordinal);

    internal string? Protect(string? value, Guid job, ProtectedField field)
    {
        if (string.IsNullOrEmpty(value)) return value;
        // Bound to one last context per immutable string. Never reuse
        // ciphertext for another row or field, or retain unbounded contexts.
        Cached entry = _cache.GetValue(value, static _ => new Cached());
        lock (entry)
        {
            if (entry.Ciphertext is not null && entry.Job == job && entry.Field == field)
                return entry.Ciphertext;
            string result = Encrypt(value, job, field);
            entry.Job = job;
            entry.Field = field;
            return entry.Ciphertext = result;
        }
    }

    private string Encrypt(string value, Guid job, ProtectedField field)
    {
        int length = Encoding.UTF8.GetByteCount(value);
        if (length > MaximumBytes) throw new CryptographicException("Protected value exceeds the envelope limit.");
        byte[] plain = Encoding.UTF8.GetBytes(value);
        try
        {
            byte[] frame = new byte[Overhead + length];
            Span<byte> aad = stackalloc byte[18];
            AssociatedData(aad, job, field);
            RandomNumberGenerator.Fill(frame.AsSpan(0, NonceBytes));
            using var aes = new AesGcm(_key, TagBytes);
            aes.Encrypt(frame.AsSpan(0, NonceBytes), plain, frame.AsSpan(Overhead),
                frame.AsSpan(NonceBytes, TagBytes), aad);
            return Prefix + Convert.ToBase64String(frame);
        }
        finally { CryptographicOperations.ZeroMemory(plain); GC.KeepAlive(this); }
    }

    internal string? Unprotect(string? value, Guid job, ProtectedField field)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (!IsEnvelope(value)) throw new CryptographicException("Expected an authenticated protected value; the database was left untouched.");
        ReadOnlySpan<char> encoded = value.AsSpan(Prefix.Length);
        const int maxEncoded = ((MaximumBytes + Overhead + 2) / 3) * 4;
        if (encoded.Length < 4 || encoded.Length > maxEncoded || encoded.Length % 4 != 0)
            throw new CryptographicException("The protected envelope is malformed.");
        int padding = encoded[^1] == '=' ? encoded[^2] == '=' ? 2 : 1 : 0;
        int length = encoded.Length / 4 * 3 - padding;
        if (length <= Overhead || length > MaximumBytes + Overhead)
            throw new CryptographicException("The protected envelope length is invalid.");
        byte[] frame = new byte[length];
        if (!Convert.TryFromBase64Chars(encoded, frame, out int decoded) || decoded != length)
            throw new CryptographicException("The protected envelope is malformed.");
        byte[] plain = new byte[length - Overhead];
        try
        {
            Span<byte> aad = stackalloc byte[18];
            AssociatedData(aad, job, field);
            using var aes = new AesGcm(_key, TagBytes);
            aes.Decrypt(frame.AsSpan(0, NonceBytes), frame.AsSpan(Overhead),
                frame.AsSpan(NonceBytes, TagBytes), plain, aad);
            return Encoding.UTF8.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(plain); GC.KeepAlive(this); }
    }

    private static void AssociatedData(Span<byte> aad, Guid job, ProtectedField field)
    {
        aad[0] = 1; // envelope version
        aad[1] = (byte)field;
        job.TryWriteBytes(aad[2..]);
    }
}
