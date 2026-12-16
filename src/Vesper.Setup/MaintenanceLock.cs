using System.Diagnostics;
using Vesper.Shared;

namespace Vesper.Setup;

internal static class MaintenanceLock
{
    private static readonly TimeSpan ExitRequestConnectTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitRequestReplyTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan InstanceReleaseTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan InstancePollInterval = TimeSpan.FromMilliseconds(100);
    internal static string InstanceMutexName => WindowsObjectNames.LocalNameForCurrentUser("VESPER.SingleInstance");

    internal static IDisposable AcquireAppLock(CancellationToken ct) => AcquireAppLock(InstanceMutexName,
        token => SetupExitProtocol.RequestExitAsync(ExitRequestConnectTimeout, ExitRequestReplyTimeout, token),
        InstanceReleaseTimeout, ct);

    internal static IDisposable AcquireAppLock(string mutexName, Func<CancellationToken, Task<bool>> requestExit,
        TimeSpan releaseTimeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (TryAcquireAppLock(mutexName) is { } appLock) return appLock;

        bool accepted;
        try { accepted = requestExit(ct).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is OperationCanceledException
            || ex.GetType() == typeof(InvalidDataException))
        {
            if (TryAcquireAppLock(mutexName) is { } releasedLock) return releasedLock;
            throw new IOException("Setup could not confirm a cooperative VESPER shutdown. Close VESPER from its tray menu, then try again.", ex);
        }

        ct.ThrowIfCancellationRequested();
        if (!accepted)
            throw new IOException("VESPER is still running. Accept its exit prompt or close VESPER from its tray menu, then try setup again.");

        Stopwatch wait = Stopwatch.StartNew();
        do
        {
            if (ct.WaitHandle.WaitOne(InstancePollInterval)) ct.ThrowIfCancellationRequested();
            if (TryAcquireAppLock(mutexName) is { } releasedLock) return releasedLock;
        }
        while (wait.Elapsed < releaseTimeout);

        throw new IOException("VESPER accepted the exit request but has not released its running lock. Wait for VESPER to finish closing, then try setup again.");
    }

    // Called only after the desktop lock has been acquired and a file move
    // has exhausted its normal retry window. Never stop another installation.
    internal static bool CloseBrowserHelpers(string hostPath, Func<bool> confirm, CancellationToken ct)
    {
        InstallTransaction.CheckPath(hostPath);
        using var current = Process.GetCurrentProcess();
        Process[] processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(hostPath));
        var helpers = new List<Process>();
        try
        {
            foreach (Process process in processes)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Keep the process handle open across confirmation so a
                    // reused PID cannot identify a different process.
                    _ = process.SafeHandle;
                    if (!process.HasExited && process.SessionId == current.SessionId
                        && string.Equals(process.MainModule?.FileName, hostPath, StringComparison.OrdinalIgnoreCase))
                        helpers.Add(process);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Exited or inaccessible: do not guess which process it is.
                }
            }

            if (!helpers.Any(process => !process.HasExited)) return true;
            if (!confirm()) return false;
            ct.ThrowIfCancellationRequested();
            foreach (Process process in helpers)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!process.HasExited) process.Kill();
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                if (!process.WaitForExit(5000))
                    throw new IOException("VESPER's browser helper is still closing. Please try again.");
            }
            return true;
        }
        finally
        {
            foreach (Process process in processes) process.Dispose();
        }
    }

    private static AppLock? TryAcquireAppLock(string mutexName)
    {
        var mutex = new Mutex(initiallyOwned: false, mutexName);
        try
        {
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException)
            {
                // WaitOne grants ownership when the previous owner exited without releasing.
                acquired = true;
            }
            if (acquired) return new AppLock(mutex);
            mutex.Dispose();
            return null;
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    private sealed class AppLock(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

}
