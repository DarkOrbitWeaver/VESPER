using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Vesper.Engine;

// Media Foundation exposes IUnknown-based COM interfaces. Keep exact native
// ABI slots and explicit reference ownership rather than runtime-generated RCWs.
// The converter is confined to its initialized COM apartment.
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsMediaConverter
{
    private const int EPointer = unchecked((int)0x80004003);
    private static readonly Guid AttributesId = new("2cd2d921-c447-44a7-a13c-4adabfc247e3");

    private abstract class ComHandle(nint pointer) : IDisposable
    {
        private nint _pointer = pointer;
        internal nint Pointer => _pointer != 0 ? _pointer : throw new ObjectDisposedException(GetType().Name);
        protected nint Slot(int index) => (*(nint**)Pointer)[index];
        internal nint Query(in Guid iid)
        {
            nint value = 0;
            int hr;
            fixed (Guid* id = &iid)
                hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(0))(Pointer, id, &value);
            if (hr >= 0) return value;
            ReleasePointer(value);
            return 0;
        }
        public void Dispose() => ReleasePointer(Interlocked.Exchange(ref _pointer, 0));
    }

    private static void ReleasePointer(nint pointer)
    {
        if (pointer != 0)
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)pointer)[2])(pointer);
    }

    // Each successful factory/out parameter owns one COM reference. Even a
    // failed HRESULT with a stray pointer is released. Optional samples may be null.
    private static int Take<T>(int hr, nint pointer, Func<nint, T> create, out T value, bool optional = false)
        where T : ComHandle
    {
        value = null!;
        if (hr < 0 || pointer == 0)
        {
            ReleasePointer(pointer);
            return hr >= 0 && !optional ? EPointer : hr;
        }
        try { value = create(pointer); }
        catch { ReleasePointer(pointer); throw; }
        return hr;
    }

    [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll", ExactSpelling = true)] private static extern void CoUninitialize();
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFShutdown();
    [DllImport("mfplat.dll", EntryPoint = "MFCreateMediaType", ExactSpelling = true)]
    private static extern int CreateMediaTypeNative(out nint type);
    [DllImport("mfplat.dll", EntryPoint = "MFCreateAttributes", ExactSpelling = true)]
    private static extern int CreateAttributesNative(out nint attributes, uint capacity);
    [DllImport("mfplat.dll", EntryPoint = "MFCreateFile", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CreateFileNative(int accessMode, int openMode, int flags, string path, out nint stream);
    [DllImport("mfreadwrite.dll", EntryPoint = "MFCreateSourceReaderFromByteStream", ExactSpelling = true)]
    private static extern int CreateReaderNative(nint stream, nint attributes, out nint reader);
    [DllImport("mfreadwrite.dll", EntryPoint = "MFCreateSinkWriterFromURL", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int CreateWriterNative(string url, nint stream, nint attributes, out nint writer);

    private static int MFCreateMediaType(out IMediaType type) =>
        Take(CreateMediaTypeNative(out nint p), p, static p => new IMediaType(p), out type);
    private static int MFCreateAttributes(out IAttributes attributes, uint capacity) =>
        Take(CreateAttributesNative(out nint p, capacity), p, static p => new IAttributes(p), out attributes);
    private static int MFCreateFile(int accessMode, int openMode, int flags, string path, out IByteStream stream) =>
        Take(CreateFileNative(accessMode, openMode, flags, path, out nint p), p, static p => new IByteStream(p), out stream);
    private static int MFCreateSourceReaderFromByteStream(IByteStream stream, IAttributes? attributes, out ISourceReader reader) =>
        Take(CreateReaderNative(stream.Pointer, attributes?.Pointer ?? 0, out nint p), p, static p => new ISourceReader(p), out reader);
    private static int MFCreateSinkWriterFromURL(string url, IByteStream stream, IAttributes? attributes, out ISinkWriter writer) =>
        Take(CreateWriterNative(url, stream.Pointer, attributes?.Pointer ?? 0, out nint p), p, static p => new ISinkWriter(p), out writer);

    private sealed class IByteStream(nint pointer) : ComHandle(pointer)
    {
        internal IAttributes? QueryAttributes()
        {
            nint p = Query(AttributesId);
            if (p == 0) return null;
            try { return new IAttributes(p); }
            catch { ReleasePointer(p); throw; }
        }
    }

    // IMFAttributes slots follow IUnknown (0-2). IMFMediaType and IMFSample
    // inherit these exact slots in the Windows SDK.
    private class IAttributes(nint pointer) : ComHandle(pointer)
    {
        internal int GetUINT32(in Guid key, out uint value)
        {
            value = 0;
            fixed (Guid* k = &key)
            fixed (uint* v = &value)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(7))(Pointer, k, v);
        }
        internal int GetUINT64(in Guid key, out ulong value)
        {
            value = 0;
            fixed (Guid* k = &key)
            fixed (ulong* v = &value)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)Slot(8))(Pointer, k, v);
        }
        internal int GetGUID(in Guid key, out Guid value)
        {
            value = default;
            fixed (Guid* k = &key)
            fixed (Guid* v = &value)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(10))(Pointer, k, v);
        }
        internal int SetUINT32(in Guid key, uint value)
        {
            fixed (Guid* k = &key)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(21))(Pointer, k, value);
        }
        internal int SetUINT64(in Guid key, ulong value)
        {
            fixed (Guid* k = &key)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(22))(Pointer, k, value);
        }
        internal int SetGUID(in Guid key, in Guid value)
        {
            fixed (Guid* k = &key)
            fixed (Guid* v = &value)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(24))(Pointer, k, v);
        }
        internal int SetString(in Guid key, string value)
        {
            fixed (Guid* k = &key)
            fixed (char* v = value)
                return ((delegate* unmanaged[Stdcall]<nint, Guid*, char*, int>)Slot(25))(Pointer, k, v);
        }
    }

    private sealed class IMediaType(nint pointer) : IAttributes(pointer);
    private sealed class ISample(nint pointer) : IAttributes(pointer);

    private sealed class ISourceReader(nint pointer) : ComHandle(pointer)
    {
        internal int SetStreamSelection(uint index, bool selected) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, int, int>)Slot(4))(Pointer, index, selected ? 1 : 0);
        internal int GetNativeMediaType(uint index, uint typeIndex, out IMediaType type)
        {
            nint p = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Slot(5))(Pointer, index, typeIndex, &p);
            return Take(hr, p, static p => new IMediaType(p), out type);
        }
        internal int GetCurrentMediaType(uint index, out IMediaType type)
        {
            nint p = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(6))(Pointer, index, &p);
            return Take(hr, p, static p => new IMediaType(p), out type);
        }
        internal int SetCurrentMediaType(uint index, nint reserved, IMediaType type) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Slot(7))(Pointer, index, reserved, type.Pointer);
        internal int ReadSample(uint index, uint flags, out uint actual, out uint resultFlags, out long timestamp, out ISample? sample)
        {
            actual = resultFlags = 0;
            timestamp = 0;
            nint p = 0;
            int hr;
            fixed (uint* a = &actual)
            fixed (uint* f = &resultFlags)
            fixed (long* t = &timestamp)
                hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)Slot(9))(Pointer, index, flags, a, f, t, &p);
            return Take<ISample>(hr, p, static p => new ISample(p), out sample!, optional: true);
        }
    }

    private sealed class ISinkWriter(nint pointer) : ComHandle(pointer)
    {
        internal int AddStream(IMediaType type, out uint index)
        {
            index = 0;
            fixed (uint* i = &index)
                return ((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)Slot(3))(Pointer, type.Pointer, i);
        }
        internal int SetInputMediaType(uint index, IMediaType type, nint attributes) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Slot(4))(Pointer, index, type.Pointer, attributes);
        internal int BeginWriting() => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(5))(Pointer);
        internal int WriteSample(uint index, ISample sample) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, nint, int>)Slot(6))(Pointer, index, sample.Pointer);
        internal int SendStreamTick(uint index, long timestamp) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, long, int>)Slot(7))(Pointer, index, timestamp);
        internal int Finish() => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(11))(Pointer);
    }
}
