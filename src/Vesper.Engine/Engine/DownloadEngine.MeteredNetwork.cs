using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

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
            && !_forced.Contains(job.Id) && !_cancelling.Contains(job.Id)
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
        NetworkCostStatus.Metered => "The system reports a metered connection. Choose Start now for this download or turn off the metered-network setting.",
        _ => "The system cannot report this connection's cost. Choose Start now for this download or turn off the metered-network setting."
    };

    internal RunOutcome MeteredNetworkStopOutcome()
    {
        NetworkCostStatus status = ReadNetworkCostStatus();
        if (!Options.PauseOnMeteredNetwork)
            return new RunOutcome(JobState.Queued, "network-policy-disabled", "The metered-network pause was turned off. The download will resume.");
        if (status == NetworkCostStatus.Unmetered)
            return new RunOutcome(JobState.Queued, "network-cost-changed", "The system reports an unmetered connection. The download will resume.");

        string reason = status == NetworkCostStatus.Metered ? "metered-network" : "network-cost-unknown";
        return new RunOutcome(JobState.WaitingForNetwork, reason, MeteredNetworkMessage(status));
    }

    private void DisposeMeteredNetworkWatcher()
    {
        if (OperatingSystem.IsWindows()) _networkCostWatcher?.Dispose();
        _networkCostWatcher = null;
    }

    [SupportedOSPlatform("windows")]
    internal sealed partial class NetworkCostWatcher : IDisposable
    {
        private static readonly Guid NetworkListManagerClassId = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
        private static readonly Guid CostEventsId = new("DCB00009-570F-4A9B-8D69-199FDBA5723B");
        private readonly INetworkCostManager _manager;
        private static readonly Guid NetworkCostManagerId = new("DCB00008-570F-4A9B-8D69-199FDBA5723B");
        private static readonly StrategyBasedComWrappers Com = new();
        private readonly ICostConnectionPoint _connectionPoint;
        private readonly CostEventSink _sink;
        private readonly int _cookie;
        private readonly Action<NetworkCostStatus> _changed;
        private readonly object _gate = new();
        private int _status;
        private int _disposed;

        public NetworkCostStatus Status => (NetworkCostStatus)Volatile.Read(ref _status);

        public NetworkCostWatcher(Action<NetworkCostStatus> changed)
        {
            _changed = changed;
            const uint inProcessOrLocalServer = 5;
            Marshal.ThrowExceptionForHR(CoCreateInstance(NetworkListManagerClassId, 0, inProcessOrLocalServer, NetworkCostManagerId, out nint pointer));
            object instance;
            try { instance = Com.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance); }
            finally { Marshal.Release(pointer); }
            ICostConnectionPoint? point = null;
            CostEventSink? sink = null;
            int cookie = 0;
            bool advised = false;
            try
            {
                _manager = (INetworkCostManager)instance;
                ((ICostConnectionPointContainer)instance).FindConnectionPoint(CostEventsId, out point);
                if (point is null) throw new COMException("Network cost notifications are unavailable.");
                sink = new CostEventSink(QueueRefresh);
                RefreshStatus(out _);
                unsafe
                {
                    void* callback = ComInterfaceMarshaller<INetworkCostManagerEvents>.ConvertToUnmanaged(sink);
                    try { point.Advise((nint)callback, out cookie); }
                    finally { ComInterfaceMarshaller<INetworkCostManagerEvents>.Free(callback); }
                }
                advised = true;
                _connectionPoint = point;
                _sink = sink;
                _cookie = cookie;
                RefreshStatus(out _);
            }
            catch
            {
                if (point is not null)
                {
                    if (advised)
                    {
                        try { point.Unadvise(cookie); }
                        catch (COMException) { }
                    }
                    if ((object?)point is ComObject wrapper) wrapper.FinalRelease();
                }
                if (instance is ComObject manager) manager.FinalRelease();
                throw;
            }
        }

        private bool RefreshStatus(out NetworkCostStatus status)
        {
            lock (_gate)
            {
                int result = _manager.GetCost(out uint cost, IntPtr.Zero);
                status = result < 0 ? NetworkCostStatus.Unknown : ClassifyCost(cost);
                int previous = _status;
                Volatile.Write(ref _status, (int)status);
                return previous != (int)status;
            }
        }

        private void QueueRefresh()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                NetworkCostStatus next;
                bool changed;
                try { changed = RefreshStatus(out next); }
                catch
                {
                    next = NetworkCostStatus.Unknown;
                    changed = SetUnknownStatus();
                }
                if (Volatile.Read(ref _disposed) != 0) return;

                if (changed) _changed(next);
            });
        }

        private bool SetUnknownStatus()
        {
            lock (_gate)
            {
                int previous = _status;
                Volatile.Write(ref _status, (int)NetworkCostStatus.Unknown);
                return previous != (int)NetworkCostStatus.Unknown;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_gate)
            {
                try { _connectionPoint.Unadvise(_cookie); }
                catch (COMException) { }
                if ((object)_connectionPoint is ComObject point) point.FinalRelease();
                if ((object)_manager is ComObject manager) manager.FinalRelease();
            }
        }

        private static NetworkCostStatus ClassifyCost(uint cost)
        {
            const uint unrestricted = 0x00000001;
            const uint fixedCost = 0x00000002;
            const uint variableCost = 0x00000004;
            const uint overDataLimit = 0x00010000;
            const uint roaming = 0x00040000;
            const uint approachingDataLimit = 0x00080000;
            const uint meteredFlags = fixedCost | variableCost | overDataLimit | roaming | approachingDataLimit;

            if ((cost & meteredFlags) != 0) return NetworkCostStatus.Metered;
            return (cost & unrestricted) != 0 ? NetworkCostStatus.Unmetered : NetworkCostStatus.Unknown;
        }

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(in Guid classId, nint outer, uint context, in Guid interfaceId, out nint instance);

        [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("B196B284-BAB4-101A-B69C-00AA00341D07")]
        internal partial interface ICostConnectionPointContainer
        {
            void EnumConnectionPoints();
            void FindConnectionPoint(in Guid interfaceId,
                [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ICostConnectionPoint>))] out ICostConnectionPoint point);
        }

        [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("B196B286-BAB4-101A-B69C-00AA00341D07")]
        internal partial interface ICostConnectionPoint
        {
            void GetConnectionInterface();
            void GetConnectionPointContainer();
            void Advise(nint callback, out int cookie);
            void Unadvise(int cookie);
        }

        [GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper), Guid("DCB00009-570F-4A9B-8D69-199FDBA5723B")]
        internal partial interface INetworkCostManagerEvents
        {
            [PreserveSig] int CostChanged(uint newCost, IntPtr destinationAddress);
            [PreserveSig] int DataPlanStatusChanged(IntPtr destinationAddress);
        }

        [GeneratedComClass]
        internal sealed partial class CostEventSink(Action refresh) : INetworkCostManagerEvents
        {
            public int CostChanged(uint newCost, IntPtr destinationAddress)
            {
                refresh();
                return 0;
            }

            public int DataPlanStatusChanged(IntPtr destinationAddress)
            {
                refresh();
                return 0;
            }
        }

        [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper), Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B")]
        internal partial interface INetworkCostManager
        {
            [PreserveSig] int GetCost(out uint cost, IntPtr destinationAddress);
            [PreserveSig] int GetDataPlanStatus(IntPtr status, IntPtr destinationAddress);
            void SetDestinationAddresses();
        }
    }
}
