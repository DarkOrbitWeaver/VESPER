using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vesper.Engine;

internal static class LinuxFiles
{
    private const int CurrentDirectory = -100;
    private const int NoFollow = 0x20000, CloseOnExec = 0x80000;
    private const int Directory = 0x10000, PathOnly = 0x200000;
    private const int Create = 0x40, Exclusive = 0x80, NonBlocking = 0x800;
    private const int EmptyPath = 0x1000, RemoveDirectory = 0x200;
    private const uint BasicStats = 0x7ff, BirthTime = 0x800, Inode = 0x100, MountIdMask = 0x1000, NoReplace = 1;
    private const int NotFound = 2;

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStat
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
        [FieldOffset(20)] internal uint User;
        [FieldOffset(28)] internal ushort Mode;
        [FieldOffset(32)] internal ulong Inode;
        [FieldOffset(80)] internal long CreatedSeconds;
        [FieldOffset(88)] internal uint CreatedNanoseconds;
        [FieldOffset(136)] internal uint DeviceMajor;
        [FieldOffset(140)] internal uint DeviceMinor;
        [FieldOffset(144)] internal ulong MountId;
    }

    internal static string Identity(SafeFileHandle handle)
    {
        FileStat file = Stat(handle);
        if ((file.Mask & (BirthTime | Inode)) != (BirthTime | Inode) || file.Inode == 0)
            throw new IOException("This filesystem did not provide a stable file identity and creation time.");
        return FormattableString.Invariant(
            $"{file.DeviceMajor:X8}{file.DeviceMinor:X8}{file.Inode:X16}{file.CreatedSeconds:X16}{(ulong)file.CreatedNanoseconds:X16}");
    }

    internal static bool SameVolume(SafeFileHandle file, SafeFileHandle folder)
    {
        try
        {
            FileStat source = Stat(file, includeMountId: true);
            FileStat destination = Stat(folder, includeMountId: true);
            return (source.Mask & MountIdMask) != 0 && (destination.Mask & MountIdMask) != 0
                && source.DeviceMajor == destination.DeviceMajor && source.DeviceMinor == destination.DeviceMinor
                && source.MountId == destination.MountId;
        }
        catch (IOException)
        {
            // Unknown mount boundaries use the verified copy path instead of risking EXDEV at publish time.
            return false;
        }
    }

    private static FileStat Stat(SafeFileHandle handle, bool includeMountId = false)
    {
        uint mask = BasicStats | BirthTime;
        if (includeMountId) mask |= MountIdMask;
        if (StatAt(handle, "", EmptyPath, mask, out FileStat stat) != 0)
            throw Error(Marshal.GetLastPInvokeError(), "opened file");
        return stat;
    }

    internal static SafeFileHandle OpenDirectory(string path)
    {
        SafeFileHandle current = OpenRoot(path);
        try
        {
            foreach (string name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                SafeFileHandle next = OpenEntry(current, name, PathOnly | Directory | NoFollow | CloseOnExec);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("The download folder path is invalid.");
        int fd = OpenAtRoot(CurrentDirectory, "/", PathOnly | Directory | CloseOnExec, 0);
        if (fd < 0) throw Error(Marshal.GetLastPInvokeError(), "/");
        return new SafeFileHandle((nint)fd, ownsHandle: true);
    }

    private static SafeFileHandle OpenEntry(SafeFileHandle directory, string name, int flags, uint mode = 0)
    {
        int fd = OpenAt(directory, name, flags, mode);
        if (fd < 0) throw Error(Marshal.GetLastPInvokeError(), name);
        return new SafeFileHandle((nint)fd, ownsHandle: true);
    }

    internal static SafeFileHandle OpenFile(string path, FileMode mode, FileAccess access)
    {
        using SafeFileHandle directory = OpenDirectory(Path.GetDirectoryName(path)!);
        int accessFlags = access == FileAccess.Read ? 0 : 2;
        int createFlags = mode switch
        {
            FileMode.CreateNew => Create | Exclusive,
            FileMode.OpenOrCreate => Create,
            FileMode.Open => 0,
            _ => throw new IOException("Unsupported temporary file open mode.")
        };
        return OpenPlainFile(directory, Path.GetFileName(path), accessFlags | createFlags);
    }

    private static SafeFileHandle OpenPlainFile(SafeFileHandle directory, string name, int flags)
    {
        // O_NONBLOCK lets us reject a substituted FIFO without waiting for another process.
        SafeFileHandle handle = OpenEntry(directory, name, flags | NoFollow | CloseOnExec | NonBlocking, 0x180);
        try
        {
            FileStat file = Stat(handle);
            if ((file.Mode & 0xF000) != 0x8000 || file.Links != 1)
                throw new IOException("A temporary path does not point to a regular file with one link.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static void Move(string source, string target, string expected, Action? duringMove)
    {
        string sourceDirectory = Path.GetDirectoryName(source)!;
        string targetDirectory = Path.GetDirectoryName(target)!;
        using SafeFileHandle sourceFolder = OpenDirectory(sourceDirectory);
        using SafeFileHandle targetFolder = OpenDirectory(targetDirectory);
        string sourceName = Path.GetFileName(source), targetName = Path.GetFileName(target);
        using SafeFileHandle sourceFile = OpenPlainFile(sourceFolder, sourceName, 0);
        RequireIdentity(sourceFile, expected);
        duringMove?.Invoke();
        // A directory fd keeps the rename inside its opened directory. Recheck the user-facing paths
        // after the callback so a renamed or substituted folder cannot receive the output by mistake.
        using SafeFileHandle currentSource = OpenDirectory(sourceDirectory);
        using SafeFileHandle currentTarget = OpenDirectory(targetDirectory);
        RequireIdentity(currentSource, Identity(sourceFolder));
        RequireIdentity(currentTarget, Identity(targetFolder));
        using SafeFileHandle currentFile = OpenPlainFile(sourceFolder, sourceName, 0);
        RequireIdentity(currentFile, expected);
        Rename(sourceFolder, sourceName, targetFolder, targetName);
        try
        {
            using SafeFileHandle moved = OpenPlainFile(targetFolder, targetName, 0);
            RequireIdentity(moved, expected);
        }
        catch (IOException)
        {
            // POSIX renames a name, so keep a substituted file recoverable if it raced the recheck.
            Rename(targetFolder, targetName, sourceFolder, sourceName);
            throw;
        }
    }

    internal static void Delete(SafeFileHandle file, string path)
    {
        string expected = Identity(file);
        using SafeFileHandle directory = OpenDirectory(Path.GetDirectoryName(path)!);
        string name = Path.GetFileName(path);
        using SafeFileHandle current = OpenPlainFile(directory, name, 0);
        RequireIdentity(current, expected);
        string quarantine = ".vesper-delete-" + Guid.NewGuid().ToString("N");
        if (MakeDirectory(directory, quarantine, 0x1c0) != 0)
            throw Error(Marshal.GetLastPInvokeError(), quarantine);
        try
        {
            using SafeFileHandle folder = OpenEntry(directory, quarantine, PathOnly | Directory | NoFollow | CloseOnExec);
            FileStat privateDirectory = Stat(folder);
            if (privateDirectory.User != EffectiveUser() || (privateDirectory.Mode & 0x3f) != 0)
                throw new IOException("The deletion folder is no longer private.");
            Rename(directory, name, folder, name);
            try
            {
                using SafeFileHandle moved = OpenPlainFile(folder, name, 0);
                RequireIdentity(moved, expected);
                if (Unlink(folder, name, 0) != 0) throw Error(Marshal.GetLastPInvokeError(), name);
            }
            catch (IOException)
            {
                Rename(folder, name, directory, name);
                throw;
            }
        }
        finally
        {
            // An interrupted or refused removal leaves the file on disk.
            _ = Unlink(directory, quarantine, RemoveDirectory);
        }
    }

    private static void RequireIdentity(SafeFileHandle handle, string expected)
    {
        if (!string.Equals(Identity(handle), expected, StringComparison.Ordinal))
            throw new IOException("The path now contains a different file or directory.");
    }

    private static void Rename(SafeFileHandle source, string sourceName, SafeFileHandle target, string targetName)
    {
        if (RenameAt(source, sourceName, target, targetName, NoReplace) != 0)
            throw Error(Marshal.GetLastPInvokeError(), targetName);
    }

    private static IOException Error(int code, string path)
    {
        string message = $"{path}: {new Win32Exception(code).Message}";
        return code == NotFound ? new FileNotFoundException(message, path) : new IOException(message, unchecked((int)0x80070000) | code);
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out FileStat stat);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAtRoot(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt(SafeFileHandle source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName,
        SafeFileHandle target, [MarshalAs(UnmanagedType.LPUTF8Str)] string targetName, uint flags);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MakeDirectory(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint mode);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int Unlink(SafeFileHandle directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();
}
