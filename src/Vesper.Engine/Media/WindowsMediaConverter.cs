using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Vesper.Engine;

/// <summary>Streams through the Windows Media Foundation reader and MP4 writer. No codecs are shipped by VESPER.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsMediaConverter
{
    private const uint AllStreams = 0xfffffffe, AnyStream = 0xfffffffe;
    private const uint EndOfStream = 2, StreamChanged = 0x30, StreamTick = 0x100;
    private static readonly Guid EnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    private static readonly Guid DisableThrottling = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    private static readonly Guid OriginName = new("fc358288-3cb6-460c-a424-b6681260375a");
    private static readonly Guid AdvancedVideoProcessing = new("0f81da2c-b537-4672-a8b2-a681b17307a3");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Video = MediaGuid(0x73646976), Audio = MediaGuid(0x73647561);
    private static readonly Guid H264 = MediaGuid(0x34363248), Nv12 = MediaGuid(0x3231564e);
    private static readonly Guid I420 = MediaGuid(0x30323449), Yv12 = MediaGuid(0x32315659);
    private static readonly Guid Aac = MediaGuid(0x1610), Mp3 = MediaGuid(0x55), Pcm = MediaGuid(1);
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid InterlacedSample = new("b1d5830a-deb8-40e3-90fa-389943716461");
    private static readonly Guid TransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid VideoPrimaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid NominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    private static readonly Guid Channels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid SampleRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid BlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid AvgBytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");

    private static Guid MediaGuid(int format) => new(format, 0, 0x0010, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71);

    private readonly record struct TrackFormat(Guid Subtype, ulong FrameSize, uint SampleRate, uint Channels);
    private readonly record struct TrackWriter(uint Index, TrackFormat Format);

    public static void Convert(string source, string extension, string destination, MediaOutput output, CancellationToken ct,
        DemuxedTrack? timing = null, Action<double>? progress = null)
    {
        using var destinationOwner = CreateOwnedOutputStage(destination, out string identity);
        ConvertOwnedStage(source, extension, destination, output, ct, destinationOwner, identity, timing, progress);
    }

    internal static void ConvertOwnedStage(string source, string extension, string destination, MediaOutput output,
        CancellationToken ct, FileStream destinationOwner, string expectedIdentity, DemuxedTrack? timing = null,
        Action<double>? progress = null)
    {
        PathSafety.RequireTemporaryIdentity(destinationOwner.SafeFileHandle, expectedIdentity);
        RequireOwnedPathIdentity(destination, expectedIdentity);
        ConvertCore(source, extension, destination, output, timing, ct, progress, destinationOwner, expectedIdentity);
        PathSafety.RequireTemporaryIdentity(destinationOwner.SafeFileHandle, expectedIdentity);
        RequireOwnedPathIdentity(destination, expectedIdentity);
    }

    internal static FileStream CreateOwnedOutputStage(string path, out string identity,
        Func<SafeFileHandle, string?>? identityReader = null)
    {
        SafeFileHandle created = PathSafety.OpenTemporaryHandle(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, allowDelete: true);
        FileStream? owner = null;
        string? createdIdentity = null;
        bool creatorClosed = false;
        try
        {
            createdIdentity = (identityReader ?? PathSafety.TemporaryFileIdentity)(created)
                ?? throw new IOException("The drive did not provide a stable temporary file ID.");
            identity = createdIdentity;
            created.Dispose();
            creatorClosed = true;
            owner = PathSafety.OpenTemporaryStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            PathSafety.RequireTemporaryIdentity(owner.SafeFileHandle, identity);
            return owner;
        }
        catch (Exception creationError)
        {
            owner?.Dispose();
            try
            {
                if (!creatorClosed)
                {
                    PathSafety.DeleteOpenTemporaryFile(created, path);
                }
                else if (createdIdentity is null)
                {
                    throw new IOException("The stage identity was not available for safe cleanup.");
                }
                else if (!PathSafety.TryDeleteTemporaryFile(path, createdIdentity, out string cleanupError))
                    throw new IOException(cleanupError);
            }
            catch (Exception cleanupError)
            {
                throw new IOException("A newly created Media Foundation stage could not be removed after identity capture failed.",
                    new AggregateException(creationError, cleanupError));
            }
            finally
            {
                created.Dispose();
            }
            throw;
        }
    }

    private static void RequireOwnedPathIdentity(string path, string expectedIdentity)
    {
        using var current = PathSafety.OpenTemporaryHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        PathSafety.RequireTemporaryIdentity(current, expectedIdentity);
    }

    private static void ConvertCore(string source, string extension, string destination, MediaOutput output,
        DemuxedTrack? timing, CancellationToken ct, Action<double>? progress, FileStream destinationOwner,
        string expectedIdentity)
    {
        ct.ThrowIfCancellationRequested();
        Check(CoInitializeEx(IntPtr.Zero, 0), "initializing COM");
        try
        {
            Check(MFStartup(0x20070, 1), "starting Media Foundation"); // MFSTARTUP_NOSOCKET
            try { Encode(source, extension, destination, output, timing, ct, progress, destinationOwner, expectedIdentity); }
            finally { MFShutdown(); }
        }
        finally { CoUninitialize(); }
    }

    private static void Encode(string source, string extension, string destination, MediaOutput output, DemuxedTrack? timing,
        CancellationToken ct, Action<double>? progress, FileStream destinationOwner, string expectedIdentity)
    {
        IByteStream? input = null, target = null;
        IAttributes? settings = null, writerSettings = null;
        ISourceReader? reader = null;
        ISinkWriter? writer = null;
        try
        {
            Check(MFCreateFile(1, 0, 0, source, out input), "opening the source");
            if (input is not IAttributes attributes) throw new NotSupportedException("Windows could not identify the source container.");
            Check(attributes.SetString(OriginName, source + extension), "identifying the source container");
            Check(MFCreateAttributes(out settings, 2), "creating decoder settings");
            Check(settings.SetUINT32(EnableHardwareTransforms, 1), "enabling available hardware decoders");
            if (output == MediaOutput.Mp4)
            {
                Check(settings.SetUINT32(AdvancedVideoProcessing, 1), "preserving the source display size");
            }
            Check(MFCreateSourceReaderFromByteStream(input, settings, out reader), "opening a decoder for the source container");
            PathSafety.RequireTemporaryIdentity(destinationOwner.SafeFileHandle, expectedIdentity);
            Check(MFCreateFile(3, 2, 0, destination, out target), "opening the owned MP4 output");
            PathSafety.RequireTemporaryIdentity(destinationOwner.SafeFileHandle, expectedIdentity);
            Check(MFCreateAttributes(out writerSettings, 2), "creating encoder settings");
            Check(writerSettings.SetUINT32(EnableHardwareTransforms, 1), "enabling available hardware encoders");
            Check(writerSettings.SetUINT32(DisableThrottling, 1), "enabling offline conversion speed");
            Check(MFCreateSinkWriterFromURL(destination, target, writerSettings, out writer), "opening the MP4 writer");
            Check(reader.SetStreamSelection(AllStreams, false), "selecting the source tracks");

            var indexes = new Dictionary<uint, TrackWriter>();
            bool hasAudio = false, hasVideo = false;
            bool wantVideo = output == MediaOutput.Mp4;
            for (uint i = 0; reader.GetNativeMediaType(i, 0, out IMediaType type) >= 0; i++)
            {
                try
                {
                    Check(type.GetGUID(MajorType, out Guid major), "identifying a media track");
                    if (major == Video && wantVideo && !hasVideo)
                    {
                        indexes.Add(i, AddTrack(reader, writer, i, type, video: true, timing));
                        hasVideo = true;
                    }
                    if (major == Audio && !hasAudio)
                    {
                        indexes.Add(i, AddTrack(reader, writer, i, type, video: false, output: output));
                        hasAudio = true;
                    }
                }
                finally { Release(type); }
            }
            if (!hasAudio || hasVideo != wantVideo)
                throw new NotSupportedException("Windows could not open the selected audio and video tracks.");

            Check(writer.BeginWriting(), "starting conversion");
            long lastReport = Environment.TickCount64;
            while (indexes.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                int result = reader.ReadSample(AnyStream, 0, out uint index, out uint flags, out long time, out ISample? sample);
                if (progress is { } report && Environment.TickCount64 - lastReport >= 500)
                {
                    lastReport = Environment.TickCount64;
                    report(time / 10_000_000d);      // 100 ns units
                }
                try
                {
                    Check(result, "decoding a sample");
                    if ((flags & 1) != 0 || !indexes.TryGetValue(index, out TrackWriter stream))
                        throw new NotSupportedException("Windows could not decode a source track.");
                    if ((flags & StreamChanged) != 0)
                    {
                        TrackFormat current = ReadCurrentFormat(reader, index);
                        if (current != stream.Format)
                            throw new NotSupportedException($"The decoded track changed from {stream.Format} to {current}.");
                    }
                    if (sample is not null)
                    {
                        if (stream.Format.FrameSize != 0 && sample.GetUINT32(InterlacedSample, out uint interlaced) >= 0 && interlaced != 0)
                            throw new NotSupportedException("This interlaced source needs a different conversion path.");
                        Check(writer.WriteSample(stream.Index, sample), "encoding a sample");
                    }
                    else if ((flags & StreamTick) != 0) Check(writer.SendStreamTick(stream.Index, time), "preserving a timing gap");
                    if ((flags & EndOfStream) != 0)
                    {
                        Check(reader.SetStreamSelection(index, false), "closing a finished track");
                        indexes.Remove(index);
                    }
                }
                finally { Release(sample); }
            }
            ct.ThrowIfCancellationRequested();
            Check(writer.Finish(), "finalizing the MP4 output");
        }
        finally
        {
            Release(writer);
            Release(target);
            Release(reader);
            Release(input);
            Release(settings);
            Release(writerSettings);
        }
    }

    private static TrackWriter AddTrack(ISourceReader reader, ISinkWriter writer, uint index, IMediaType native, bool video,
        DemuxedTrack? timing = null, MediaOutput output = MediaOutput.M4a)
    {
        Check(reader.SetStreamSelection(index, true), "enabling a source track");
        Guid codec = video ? H264 : output switch
        {
            MediaOutput.Wav => Pcm,
            MediaOutput.Mp3 => Mp3,
            _ => Aac
        };
        Check(native.GetGUID(Subtype, out Guid sourceCodec), "identifying the source codec");
        if (!video && sourceCodec == codec)
        {
            Check(writer.AddStream(native, out uint passthrough), "copying the compatible track");
            Check(writer.SetInputMediaType(passthrough, native, IntPtr.Zero), "connecting the compatible track");
            return new TrackWriter(passthrough, ReadFormat(native));
        }

        IMediaType? decoded = null;
        IMediaType? encoded = null;
        var request = CreateType(video ? Video : Audio, video ? Nv12 : Pcm);
        try
        {
            if (video && timing is { Width: > 0, Height: > 0 })
                Check(request.SetUINT64(FrameSize, (ulong)timing.Width << 32 | (uint)timing.Height), "setting the source display size");
            else if (!video) Check(request.SetUINT32(BitsPerSample, 16), "setting PCM bit depth");
            int selected = reader.SetCurrentMediaType(index, IntPtr.Zero, request);
            if (video && selected < 0)
            {
                foreach (Guid layout in new[] { I420, Yv12 })
                {
                    Check(request.SetGUID(Subtype, layout), "selecting a video pixel layout");
                    selected = reader.SetCurrentMediaType(index, IntPtr.Zero, request);
                    if (selected >= 0) break;
                }
            }
            Check(selected, "opening a decoder for a source track");
            Check(reader.GetCurrentMediaType(index, out decoded), "reading decoded track properties");
            encoded = CreateType(video ? Video : Audio, codec);
            if (video) ConfigureVideo(native, decoded, encoded, timing);
            else ConfigureAudio(decoded, encoded, output);
            Check(writer.AddStream(encoded, out uint stream), "configuring the encoder");
            Check(writer.SetInputMediaType(stream, decoded, IntPtr.Zero), "connecting decoder and encoder");
            return new TrackWriter(stream, ReadFormat(decoded));
        }
        finally
        {
            Release(encoded);
            Release(decoded);
            Release(request);
        }
    }

    private static TrackFormat ReadCurrentFormat(ISourceReader reader, uint index)
    {
        Check(reader.GetCurrentMediaType(index, out IMediaType type), "checking the current track properties");
        try { return ReadFormat(type); }
        finally { Release(type); }
    }

    private static TrackFormat ReadFormat(IMediaType type)
    {
        Check(type.GetGUID(Subtype, out Guid codec), "checking the track codec");
        type.GetUINT64(FrameSize, out ulong size);
        type.GetUINT32(SampleRate, out uint rate);
        type.GetUINT32(Channels, out uint channels);
        return new TrackFormat(codec, size, rate, channels);
    }

    private static void ConfigureVideo(IMediaType native, IMediaType decoded, IMediaType encoded, DemuxedTrack? timing)
    {
        Check(decoded.GetUINT64(FrameSize, out ulong size), "reading the video size");
        if (decoded.GetUINT64(FrameRate, out ulong rate) < 0 || (uint)rate == 0 || rate >> 32 == 0)
            if (native.GetUINT64(FrameRate, out rate) < 0 || (uint)rate == 0 || rate >> 32 == 0)
                rate = timing is { DurationSeconds: > 0 }
                    ? (ulong)Math.Clamp(Math.Round(timing.Samples.Count * 1_000d / timing.DurationSeconds), 1, uint.MaxValue) << 32 | 1_000
                    : 0;
        if ((uint)rate == 0 || rate >> 32 == 0)
            throw new NotSupportedException("Windows could not determine the frame rate.");
        if (native.GetUINT32(TransferFunction, out uint transfer) >= 0 && transfer is 15 or 16)
            throw new NotSupportedException("HDR conversion would change the source colors.");
        if (native.GetUINT32(InterlaceMode, out uint interlace) >= 0 && interlace is >= 3 and <= 6)
            throw new NotSupportedException("This interlaced source needs a different conversion path.");

        Check(encoded.SetUINT64(FrameSize, size), "setting the output video size");
        Check(encoded.SetUINT64(FrameRate, rate), "setting the output frame rate");
        Check(decoded.SetUINT64(FrameRate, rate), "setting the decoded frame rate");
        ulong aspect = decoded.GetUINT64(PixelAspect, out ulong value) >= 0 && value != 0 ? value : 0x100000001;
        Check(encoded.SetUINT64(PixelAspect, aspect), "preserving the pixel aspect ratio");
        Check(encoded.SetUINT32(InterlaceMode, 2), "setting progressive video output");
        double fps = (rate >> 32) / (double)(uint)rate;
        uint bitrate = (uint)Math.Clamp((size >> 32) * (uint)size * fps / 8, 500_000, 40_000_000);
        if (encoded.GetUINT32(AvgBitrate, out uint originalRate) < 0 || originalRate == 0)
            Check(encoded.SetUINT32(AvgBitrate, bitrate), "setting the video bitrate");
        foreach (Guid property in new[] { TransferFunction, VideoPrimaries, YuvMatrix, NominalRange })
        {
            if (decoded.GetUINT32(property, out uint color) >= 0 || native.GetUINT32(property, out color) >= 0)
                Check(encoded.SetUINT32(property, color), "preserving the video color information");
        }
    }

    private static void ConfigureAudio(IMediaType decoded, IMediaType encoded, MediaOutput output)
    {
        Check(decoded.GetUINT32(Channels, out uint channels), "reading the audio channels");
        Check(decoded.GetUINT32(SampleRate, out uint rate), "reading the audio sample rate");
        Check(encoded.SetUINT32(Channels, channels), "preserving the audio channels");
        Check(encoded.SetUINT32(SampleRate, rate), "preserving the audio sample rate");
        if (output != MediaOutput.Mp3)
            Check(encoded.SetUINT32(BitsPerSample, 16), "configuring the audio output");
        if (output == MediaOutput.Wav) Check(encoded.SetUINT32(BlockAlignment, channels * 2), "aligning PCM samples");
        if (output == MediaOutput.Mp3 && (channels is not (1 or 2) || rate is not (32_000 or 44_100 or 48_000)))
            throw new NotSupportedException("The MP3 encoder supports mono or stereo audio at 32, 44.1, or 48 kHz.");
        uint averageBytes = output == MediaOutput.Wav ? rate * channels * 2 : channels == 1 ? 16_000u : 24_000u;
        Check(encoded.SetUINT32(AvgBytesPerSecond, averageBytes), "setting the audio bitrate");
    }

    private static IMediaType CreateType(Guid major, Guid codec)
    {
        Check(MFCreateMediaType(out IMediaType type), "creating a media format");
        try
        {
            Check(type.SetGUID(MajorType, major), "setting the media type");
            Check(type.SetGUID(Subtype, codec), "setting the media codec");
            return type;
        }
        catch { Release(type); throw; }
    }

    private static void Check(int hresult, string operation)
    {
        if (hresult < 0) throw new COMException($"Windows Media Foundation failed while {operation} (0x{hresult:X8}).", hresult);
    }

    private static void Release(object? value)
    {
        if (value is ComObject wrapper) wrapper.FinalRelease();
    }

    [DllImport("ole32.dll", ExactSpelling = true)] private static extern int CoInitializeEx(IntPtr reserved, uint mode);
    [DllImport("ole32.dll", ExactSpelling = true)] private static extern void CoUninitialize();
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", ExactSpelling = true)] private static extern int MFShutdown();
    [LibraryImport("mfplat.dll")] private static partial int MFCreateMediaType([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IMediaType>))] out IMediaType type);
    [LibraryImport("mfplat.dll")] private static partial int MFCreateAttributes([MarshalUsing(typeof(UniqueComInterfaceMarshaller<IAttributes>))] out IAttributes attributes, uint capacity);
    [LibraryImport("mfplat.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateFile(int accessMode, int openMode, int flags, string path, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IByteStream>))] out IByteStream stream);
    [LibraryImport("mfreadwrite.dll")]
    private static partial int MFCreateSourceReaderFromByteStream(IByteStream stream, IAttributes? attributes, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISourceReader>))] out ISourceReader reader);
    [LibraryImport("mfreadwrite.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MFCreateSinkWriterFromURL(string url, IByteStream stream, IAttributes? attributes, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISinkWriter>))] out ISinkWriter writer);

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("ad4c1b00-4bf7-422f-9175-756693d9130d")]
    internal partial interface IByteStream { }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    internal partial interface IMediaType : IAttributes { }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    internal partial interface ISample : IAttributes { }

    // Unused methods only reserve their slots in the native COM vtables.
    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    internal partial interface IAttributes
    {
        void GetItem();
        void GetItemType();
        void CompareItem();
        void Compare();
        [PreserveSig] int GetUINT32(in Guid key, out uint value);
        [PreserveSig] int GetUINT64(in Guid key, out ulong value);
        void GetDouble();
        [PreserveSig] int GetGUID(in Guid key, out Guid value);
        void GetStringLength();
        void GetString();
        void GetAllocatedString();
        void GetBlobSize();
        void GetBlob();
        void GetAllocatedBlob();
        void GetUnknown();
        void SetItem();
        void DeleteItem();
        void DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid key, uint value);
        [PreserveSig] int SetUINT64(in Guid key, ulong value);
        void SetDouble();
        [PreserveSig] int SetGUID(in Guid key, in Guid value);
        [PreserveSig] int SetString(in Guid key, string value);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993")]
    internal partial interface ISourceReader
    {
        void GetStreamSelection();
        [PreserveSig] int SetStreamSelection(uint index, [MarshalAs(UnmanagedType.Bool)] bool selected);
        [PreserveSig] int GetNativeMediaType(uint index, uint typeIndex, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IMediaType>))] out IMediaType type);
        [PreserveSig] int GetCurrentMediaType(uint index, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<IMediaType>))] out IMediaType type);
        [PreserveSig] int SetCurrentMediaType(uint index, IntPtr reserved, IMediaType type);
        void SetCurrentPosition();
        [PreserveSig] int ReadSample(uint index, uint flags, out uint actual, out uint resultFlags, out long timestamp, [MarshalUsing(typeof(UniqueComInterfaceMarshaller<ISample>))] out ISample? sample);
    }

    [GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper, StringMarshalling = StringMarshalling.Utf16), Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    internal partial interface ISinkWriter
    {
        [PreserveSig] int AddStream(IMediaType type, out uint index);
        [PreserveSig] int SetInputMediaType(uint index, IMediaType type, IntPtr attributes);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint index, ISample sample);
        [PreserveSig] int SendStreamTick(uint index, long timestamp);
        void PlaceMarker();
        void NotifyEndOfSegment();
        void Flush();
        [PreserveSig] int Finish();
    }
}
