using Microsoft.Win32.SafeHandles;

namespace Vesper.Engine;

/// <summary>A local storage failure (disk full, locked file, permissions). Never treated as a network error.</summary>
public sealed class LocalStorageException(string message, Exception inner) : IOException(message, inner)
{
    public bool IsDiskFull => ErrorClassifier.IsDiskFull(InnerException!);
}

/// <summary>
/// The private staging file. Writes are positional and may arrive out of order from several
/// connections; the coordinator guarantees they never overlap.
/// </summary>
internal sealed class PartialFile : IDisposable
{
    internal const string StagingFolderName = ".vesper-partials";

    internal static string StagingFolder(string destination) => System.IO.Path.Combine(destination, StagingFolderName);

    internal static bool IsStagingFolder(string folder, string destination) =>
        string.Equals(folder, StagingFolder(destination), StringComparison.OrdinalIgnoreCase);

    internal static string PrivateFolder(string dataDirectory) => System.IO.Path.Combine(System.IO.Path.GetFullPath(dataDirectory), "partials");

    internal static void PreparePrivateFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        if (!PathSafety.TryCheckUnlinkedDirectory(folder, out string error)) throw new IOException(error);
    }

    private readonly SafeFileHandle _handle;
    // A reopened handle has no flush proof in this session.
    private long _mutationVersion = 1;
    private long _flushedVersion;
    private bool _unclaimedNewFile;
    private string? _capturedIdentity;
    public string Path { get; }
    internal SafeFileHandle Handle => _handle;

    private PartialFile(string path, SafeFileHandle handle, bool unclaimedNewFile)
    {
        Path = path;
        _handle = handle;
        _unclaimedNewFile = unclaimedNewFile;
    }

    public static PartialFile Open(string path, bool create = true) =>
        Open(path, create ? FileMode.OpenOrCreate : FileMode.Open);

    internal static PartialFile Open(string path, FileMode mode, bool allowDelete = false)
    {
        try
        {
            // FileShare.Read lets a virus scanner read the file but blocks deletion or truncation by others.
            SafeFileHandle handle = PathSafety.OpenTemporaryHandle(path, mode, FileAccess.ReadWrite,
                FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess, allowDelete);
            return new PartialFile(path, handle, mode == FileMode.CreateNew && allowDelete);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LocalStorageException("The partial file could not be opened: " + ex.Message, ex);
        }
    }

    internal string? CaptureIdentity()
    {
        string? identity = PathSafety.TemporaryFileIdentity(_handle);
        if (_unclaimedNewFile) _capturedIdentity = identity;
        return identity;
    }

    internal void MarkIdentitySaved()
    {
        if (!_unclaimedNewFile) throw new InvalidOperationException("This partial was not created for an identity update.");
        _unclaimedNewFile = false;
        _capturedIdentity = null;
    }

    internal void DeleteUnclaimedNewFile()
    {
        if (!_unclaimedNewFile) throw new InvalidOperationException("This partial is already claimed.");
        if (_capturedIdentity is not null)
            PathSafety.RequireTemporaryIdentity(_handle, _capturedIdentity);
        PathSafety.DeleteOpenTemporaryFile(_handle, Path);
        _unclaimedNewFile = false;
        _capturedIdentity = null;
    }

    internal static PartialFile OpenOwned(DownloadJob job)
    {
        PartialFile file = Open(job.PartialPath, create: false);
        try
        {
            PathSafety.RequireTemporaryIdentity(file._handle, job.PartialIdentity);
            return file;
        }
        catch (IOException ex)
        {
            file.Dispose();
            throw new LocalStorageException(ex.Message, ex);
        }
    }

    internal static FileStream OpenOwnedRead(DownloadJob job, FileShare share = FileShare.Read,
        FileOptions options = FileOptions.SequentialScan)
    {
        FileStream file = PathSafety.OpenTemporaryStream(job.PartialPath, FileMode.Open, FileAccess.Read, share, 1 << 16, options);
        try
        {
            PathSafety.RequireTemporaryIdentity(file.SafeFileHandle, job.PartialIdentity);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public long Length => RandomAccess.GetLength(_handle);

    /// <summary>Reserves the final size up front so a full disk is discovered before hours of transfer.</summary>
    public void EnsureLength(long length)
    {
        try { if (Length < length) SetLength(length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new LocalStorageException("Could not reserve disk space: " + ex.Message, ex); }
    }

    public void Truncate(long length)
    {
        try { SetLength(length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new LocalStorageException("Could not resize the partial file: " + ex.Message, ex); }
    }

    private void SetLength(long length)
    {
        try { RandomAccess.SetLength(_handle, length); }
        finally { Interlocked.Increment(ref _mutationVersion); }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, long offset, CancellationToken ct)
    {
        try { await RandomAccess.WriteAsync(_handle, data, offset, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new LocalStorageException("Writing to disk failed: " + ex.Message, ex); }
        finally { Interlocked.Increment(ref _mutationVersion); }
    }

    public int Read(Span<byte> buffer, long offset) => RandomAccess.Read(_handle, buffer, offset);

    // Only consult this after writers have settled. Checkpoints always flush.
    internal bool NeedsFinalFlush => Volatile.Read(ref _mutationVersion) != Volatile.Read(ref _flushedVersion);

    /// <summary>Everything whose write has completed before this call is on stable storage afterwards.</summary>
    public void Flush()
    {
        // A write that finishes during this flush must not be assumed durable.
        long coveredVersion = Volatile.Read(ref _mutationVersion);
        try { RandomAccess.FlushToDisk(_handle); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new LocalStorageException("Flushing to disk failed: " + ex.Message, ex); }
        Volatile.Write(ref _flushedVersion, coveredVersion);
    }

    public void Dispose() => _handle.Dispose();
}
