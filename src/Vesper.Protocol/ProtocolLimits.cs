namespace Vesper.Engine;

internal static class BrowserBodyLimits
{
    internal const int ChunkBytes = 512 * 1024;
    internal const long MaxBytes = 16L * 1024 * 1024 * 1024;
}

internal static class HashText
{
    internal static bool TryNormalizeSha256(string text, out string normalized)
    {
        normalized = text.Trim().Replace(" ", "").ToLowerInvariant();
        return normalized.Length == 64 && normalized.All(Uri.IsHexDigit);
    }
}