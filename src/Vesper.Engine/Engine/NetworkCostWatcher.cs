using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Vesper.Engine;

// One MTA owns every COM reference from activation through unadvise/release.
// No periodic polling: the connection point signals an event when cost changes.
[SupportedOSPlatform("windows")]
internal sealed unsafe class NetworkCostWatcher : IDisposable
{
    private static readonly Guid ManagerClass = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid CostInterface = new("DCB00008-570F-4A9B-8D69-199FDBA5723B");
    private static readonly Guid ContainerInterface = new("B196B284-BAB4-101A-B69C-00AA00341D07");
    private static readonly Guid EventsInterface = new("DCB00009-570F-4A9B-8D69-199FDBA5723B");

    private readonly Action<NetworkCostStatus> _changed;
    private readonly AutoResetEvent _refresh = new(false);
    private readonly ManualResetEvent _stop = new(false);
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _worker;
    private Exception? _failure;
    private int _status;
    private int _disposed;

    public NetworkCostStatus Status => (NetworkCostStatus)Volatile.Read(ref _status);

    public NetworkCostWatcher(Action<NetworkCostStatus> changed)
    {
        _changed = changed;
        _worker = new Thread(Run) { IsBackground = true, Name = "VESPER network cost notifications" };
        try
        {
            _worker.Start();
            _ready.Wait();
            if (_failure is not null) throw new COMException("Network cost notifications are unavailable.", _failure);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Signal()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _refresh.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void Run()
    {
        nint manager = 0, container = 0, point = 0;
        void* sinkPointer = null;
        uint cookie = 0;
        bool initialized = false, advised = false, started = false;
        try
        {
            Check(CoInitializeEx(0, 0));
            initialized = true;
            Check(CoCreateInstance(in ManagerClass, 0, 21, in CostInterface, out manager));
            Guid containerId = ContainerInterface;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(manager, 0))(manager, &containerId, &container));
            Guid eventId = EventsInterface;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(container, 4))(container, &eventId, &point));

            var sink = new NetworkCostEventSink(Signal);
            sinkPointer = ComInterfaceMarshaller<INetworkCostEvents>.ConvertToUnmanaged(sink);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Slot(point, 5))(point, (nint)sinkPointer, &cookie));
            advised = true;
            Volatile.Write(ref _status, (int)ReadCost(manager));
            started = true;
            _ready.Set();

            WaitHandle[] handles = [_stop, _refresh];
            while (WaitHandle.WaitAny(handles) == 1)
            {
                NetworkCostStatus next = ReadCost(manager);
                if (Interlocked.Exchange(ref _status, (int)next) != (int)next)
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        if (Volatile.Read(ref _disposed) == 0) _changed(Status);
                    });
            }
        }
        catch (Exception ex)
        {
            if (!started) _failure = ex;
            else if (Interlocked.Exchange(ref _status, (int)NetworkCostStatus.Unknown) != (int)NetworkCostStatus.Unknown)
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    if (Volatile.Read(ref _disposed) == 0) _changed(Status);
                });
        }
        finally
        {
            if (advised) _ = ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(point, 6))(point, cookie);
            if (sinkPointer != null) ComInterfaceMarshaller<INetworkCostEvents>.Free(sinkPointer);
            Release(point);
            Release(container);
            Release(manager);
            if (initialized) CoUninitialize();
            if (!started) _ready.Set();
        }
    }

    private static NetworkCostStatus ReadCost(nint manager)
    {
        uint cost = 0;
        int result = ((delegate* unmanaged[Stdcall]<nint, uint*, nint, int>)Slot(manager, 3))(manager, &cost, 0);
        if (result < 0) return NetworkCostStatus.Unknown;
        const uint metered = 0x00000002 | 0x00000004 | 0x00010000 | 0x00040000 | 0x00080000;
        if ((cost & metered) != 0) return NetworkCostStatus.Metered;
        return (cost & 1) != 0 ? NetworkCostStatus.Unmetered : NetworkCostStatus.Unknown;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        if (_worker.IsAlive) _worker.Join();
        _ready.Dispose();
        _stop.Dispose();
        _refresh.Dispose();
    }

    private static nint Slot(nint pointer, int index) => (*(nint**)pointer)[index];
    private static void Release(nint pointer)
    {
        if (pointer != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(pointer, 2))(pointer);
    }
    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}

[GeneratedComInterface, Guid("DCB00009-570F-4A9B-8D69-199FDBA5723B")]
internal partial interface INetworkCostEvents
{
    [PreserveSig] int CostChanged(uint newCost, nint destinationAddress);
    [PreserveSig] int DataPlanStatusChanged(nint destinationAddress);
}

[GeneratedComClass]
internal sealed partial class NetworkCostEventSink(Action refresh) : INetworkCostEvents
{
    public int CostChanged(uint newCost, nint destinationAddress) { refresh(); return 0; }
    public int DataPlanStatusChanged(nint destinationAddress) { refresh(); return 0; }
}
