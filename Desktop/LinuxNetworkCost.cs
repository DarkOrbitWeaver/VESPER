using System.Diagnostics;
using Vesper.Engine;

namespace VESPER;

internal sealed class LinuxNetworkCost(Action changed) : IDisposable
{
    private const string Manager = "org.freedesktop.NetworkManager";
    private const string ObjectPath = "/org/freedesktop/NetworkManager";
    private readonly CancellationTokenSource _stop = new();
    private int _status = (int)NetworkCostStatus.Unknown;

    internal NetworkCostStatus Status => (NetworkCostStatus)Volatile.Read(ref _status);

    internal void Start() => _ = WatchAsync(_stop.Token);

    private async Task WatchAsync(CancellationToken stop)
    {
        Process? monitor = null;
        try
        {
            monitor = Gdbus("monitor", "--system", "--dest", Manager, "--object-path", ObjectPath);
            if (monitor is null) return;
            Task<string> stderr = monitor.StandardError.ReadToEndAsync(stop);
            await RefreshAsync(stop).ConfigureAwait(false);
            while (await monitor.StandardOutput.ReadLineAsync(stop).ConfigureAwait(false) is { } line)
            {
                if (line.Contains("'Metered'", StringComparison.Ordinal) || line.Contains("name owner", StringComparison.Ordinal))
                    await RefreshAsync(stop).ConfigureAwait(false);
            }
            await stderr.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        { Trace.WriteLine(ex.Message, "Network cost"); }
        finally
        {
            Stop(monitor);
            if (!stop.IsCancellationRequested) Update(NetworkCostStatus.Unknown);
        }
    }

    private async Task RefreshAsync(CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        Process? query = null;
        string result = "";
        try
        {
            query = Gdbus("call", "--system", "--timeout", "2", "--dest", Manager, "--object-path", ObjectPath,
                "--method", "org.freedesktop.DBus.Properties.Get", Manager, "Metered");
            if (query is not null)
            {
                Task<string> stderr = query.StandardError.ReadToEndAsync(timeout.Token);
                result = await query.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        finally { Stop(query); }
        if (stop.IsCancellationRequested) return;
        NetworkCostStatus status = result.Trim() switch
        {
            "(<uint32 1>,)" or "(<uint32 3>,)" => NetworkCostStatus.Metered,
            "(<uint32 2>,)" or "(<uint32 4>,)" => NetworkCostStatus.Unmetered,
            _ => NetworkCostStatus.Unknown
        };
        Update(status);
    }

    private void Update(NetworkCostStatus status)
    {
        if (Interlocked.Exchange(ref _status, (int)status) != (int)status) changed();
    }

    private static Process? Gdbus(params string[] arguments)
    {
        var info = new ProcessStartInfo("gdbus")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info);
    }

    private static void Stop(Process? process)
    {
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { process.Dispose(); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
