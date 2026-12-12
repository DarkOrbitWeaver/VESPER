namespace Vesper.Engine;

public sealed partial class DownloadEngine
{
    private NetworkCostWatcher? _networkCostWatcher;
    private int _networkCostStatus = (int)NetworkCostStatus.Unknown;

    /// <summary>Call after the saved metered-network preference changes.</summary>
    public void MeteredNetworkPreferenceChanged()
    {
        if (!Options.PauseOnMeteredNetwork)
        {
            if (OperatingSystem.IsWindows()) _networkCostWatcher?.Dispose();
            _networkCostWatcher = null;
            Volatile.Write(ref _networkCostStatus, (int)NetworkCostStatus.Unknown);
            return;
        }

        if (Options.NetworkCostProvider is not null)
        {
            NetworkCostStatus status;
            try { status = Options.NetworkCostProvider(); }
            catch { status = NetworkCostStatus.Unknown; }
            Volatile.Write(ref _networkCostStatus, (int)status);
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            Volatile.Write(ref _networkCostStatus, (int)NetworkCostStatus.Unknown);
            return;
        }

        if (_networkCostWatcher is null)
        {
            try { _networkCostWatcher = new NetworkCostWatcher(OnNetworkCostChanged); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _networkCostWatcher = null;
                Volatile.Write(ref _networkCostStatus, (int)NetworkCostStatus.Unknown);
                Log(null, "network-cost", "Windows could not report connection cost: " + ex.Message);
                return;
            }
        }

        Volatile.Write(ref _networkCostStatus, (int)_networkCostWatcher.Status);
    }

    internal void RefreshMeteredNetworkStatus()
    {
        NetworkCostStatus status = ReadNetworkCostStatus();
        OnNetworkCostChanged(status);
    }

    private NetworkCostStatus ReadNetworkCostStatus()
    {
        if (Options.NetworkCostProvider is { } provider)
        {
            try { return provider(); }
            catch { return NetworkCostStatus.Unknown; }
        }

        return (NetworkCostStatus)Volatile.Read(ref _networkCostStatus);
    }

    private void OnNetworkCostChanged(NetworkCostStatus status)
    {
        int previous = Interlocked.Exchange(ref _networkCostStatus, (int)status);
        if (previous == (int)status) return;

        try { ScheduleNext(); }
        catch (LocalStorageException ex) { Log(null, "network-cost", ex.Message); }
    }

    private bool UpdateMeteredNetworkWaitsLocked()
    {
        if (!Options.PauseOnMeteredNetwork)
        {
            WakeMeteredNetworkJobsLocked();
            return false;
        }

        NetworkCostStatus status = ReadNetworkCostStatus();
        if (status == NetworkCostStatus.Unmetered)
        {
            WakeMeteredNetworkJobsLocked();
            return false;
        }

        string reason = status == NetworkCostStatus.Metered ? "metered-network" : "network-cost-unknown";
        string message = MeteredNetworkMessage(status);
        foreach (DownloadJob job in _jobs.Values.Where(job => !_sessions.ContainsKey(job.Id)
            && !_forced.Contains(job.Id) && !_cancelling.Contains(job.Id) && job.Reason != "browser-queued"
            && (job.State == JobState.Queued || job.State == JobState.WaitingForNetwork
                && (job.Reason is "metered-network" or "network-cost-unknown"))))
        {
            if (job.State == JobState.WaitingForNetwork && job.Reason == reason
                && job.Message == message && job.NextRetryUtc is null) continue;

            try
            {
                PersistUiMutationLocked(job, pending =>
                {
                    pending.State = JobState.WaitingForNetwork;
                    pending.Reason = reason;
                    pending.Message = message;
                    pending.NextRetryUtc = null;
                });
                Changed(job);
            }
            catch (LocalStorageException ex) { Log(job.Id, "network-cost", ex.Message); }
        }

        return true;
    }

    private void WakeMeteredNetworkJobsLocked()
    {
        foreach (DownloadJob job in _jobs.Values.Where(job => !_sessions.ContainsKey(job.Id)
            && job.State == JobState.WaitingForNetwork
            && (job.Reason is "metered-network" or "network-cost-unknown")))
        {
            try
            {
                PersistUiMutationLocked(job, pending =>
                {
                    pending.State = JobState.Queued;
                    pending.Reason = "";
                    pending.Message = "";
                    pending.NextRetryUtc = null;
                });
                Changed(job);
            }
            catch (LocalStorageException ex) { Log(job.Id, "network-cost", ex.Message); }
        }
    }

    private static string MeteredNetworkMessage(NetworkCostStatus status) => status switch
    {
        NetworkCostStatus.Metered => "Windows reports a metered connection. Choose Start now for this download or turn off the metered-network setting.",
        _ => "Windows cannot report this connection's cost. Choose Start now for this download or turn off the metered-network setting."
    };

    internal RunOutcome MeteredNetworkStopOutcome()
    {
        NetworkCostStatus status = ReadNetworkCostStatus();
        if (!Options.PauseOnMeteredNetwork)
            return new RunOutcome(JobState.Queued, "network-policy-disabled", "The metered-network pause was turned off. The download will resume.");
        if (status == NetworkCostStatus.Unmetered)
            return new RunOutcome(JobState.Queued, "network-cost-changed", "Windows reports an unmetered connection. The download will resume.");

        string reason = status == NetworkCostStatus.Metered ? "metered-network" : "network-cost-unknown";
        return new RunOutcome(JobState.WaitingForNetwork, reason, MeteredNetworkMessage(status));
    }

    private void DisposeMeteredNetworkWatcher()
    {
        if (OperatingSystem.IsWindows()) _networkCostWatcher?.Dispose();
        _networkCostWatcher = null;
    }

}
