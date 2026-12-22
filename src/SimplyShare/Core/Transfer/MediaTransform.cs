using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimplyShare.Core.Transfer;

// Windows Media Foundation COM ABI (mfobjects.h, mftransform.h). No codec DLLs are shipped.
internal sealed unsafe partial class MediaTransform : IDisposable
{
    private const int NoEvent = unchecked((int)0xc00d3e80), FormatChanged = unchecked((int)0xc00d6d61);
    private const int NeedInput = unchecked((int)0xc00d6d72);
    private const int InputRequested = 601, OutputReady = 602;
    private const int ProvidesSamples = 0x100;
    private static readonly Guid Transform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid Decoder = new("62ce7e72-4c71-4d20-b15d-452831a87d9d");
    private static readonly Guid EncoderCategory = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid Events = new("2cd0bd52-bcd5-4b89-b62c-eadc0c031e7d");
    private static readonly Guid AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid Rate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid Aspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid Interlace = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid Bitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid Video = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid H264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid Nv12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private nint _mft, _events, _activation;
    private int _inputCredits;
    private long _timestamp;
    private bool _started;
    private byte[]? _decoded;
    private readonly bool _encode;
    private readonly HighResolutionTimer? _eventTimer;
    private const int TargetBitrate = 8_000_000;
    internal int Width { get; }
    internal int Height { get; }
    internal int StorageWidth { get; private set; }
    internal int StorageHeight { get; private set; }

    internal static bool Unavailable(Exception ex) => ex is COMException or NotSupportedException or
        DllNotFoundException or EntryPointNotFoundException or InvalidDataException or TimeoutException or Win32Exception;

    internal MediaTransform(bool encode, int width, int height)
    {
        if (width is <= 0 or > ScreenFrame.MaxWidth || height is <= 0 or > ScreenFrame.MaxHeight ||
            ((width | height) & 1) != 0) throw new InvalidDataException("영상 크기가 올바르지 않습니다.");
        _encode = encode;
        Width = width;
        Height = height;
        Check(MFStartup(0x20070, 1));
        _started = true;
        try
        {
            if (encode)
            {
                _eventTimer = new HighResolutionTimer();
                OpenEncoder();
            }
            else
            {
                var decoder = Decoder;
                var iid = Transform;
                nint handle;
                Check(CoCreateInstance(&decoder, 0, 1, &iid, &handle));
                _mft = handle;
                Configure();
            }
        }
        catch { Dispose(); throw; }
    }

    private void OpenEncoder()
    {
        var input = new MediaInfo { Major = Video, Sub = Nv12 };
        var output = new MediaInfo { Major = Video, Sub = H264 };
        nint* items;
        uint count;
        Check(MFTEnumEx(EncoderCategory, 0x44, &input, &output, &items, &count));
        try
        {
            for (int i = 0; i < count; i++)
            {
                _activation = items[i];
                items[i] = 0;
                try
                {
                    var iid = Transform;
                    nint handle;
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(_activation)[33])(_activation, &iid, &handle));
                    _mft = handle;
                    Configure();
                    return;
                }
                catch (COMException) when (i + 1 < count) { CloseCodec(); }
            }
            throw new NotSupportedException("하드웨어 H.264 인코더가 없습니다.");
        }
        finally
        {
            for (int i = 0; i < count; i++) Release(items[i]);
            Marshal.FreeCoTaskMem((nint)items);
        }
    }

    private void Configure()
    {
        nint attrs;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)V(_mft)[8])(_mft, &attrs));
        try
        {
            if (_encode) Set(attrs, AsyncUnlock, 1);
            Set(attrs, LowLatency, 1);
        }
        finally { Release(attrs); }

        if (_encode)
        {
            var iid = Events;
            nint events;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(_mft)[0])(_mft, &iid, &events));
            _events = events;
        }
        SetType(_encode ? 16 : 15, H264);
        if (_encode) SetType(15, Nv12);
        else SetDecoderOutput();
        Message(0x10000000);
        Message(0x10000003);
    }

    private void SetType(int slot, Guid format)
    {
        nint type;
        Check(MFCreateMediaType(&type));
        try
        {
            Set(type, MajorType, Video);
            Set(type, Subtype, format);
            SetPair(type, FrameSize, Width, Height);
            SetPair(type, Rate, 60, 1);
            SetPair(type, Aspect, 1, 1);
            Set(type, Interlace, 2);
            if (format == H264 && _encode)
            {
                Set(type, Bitrate, TargetBitrate);
                Set(type, Profile, 66);
            }
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)V(_mft)[slot])(_mft, 0, type, 0));
        }
        finally { Release(type); }
    }

    private void SetDecoderOutput()
    {
        for (int index = 0; index < 32; index++)
        {
            nint type;
            Check(((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)V(_mft)[14])(_mft, 0, index, &type));
            try
            {
                Guid key = Subtype, fmt;
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)V(type)[10])(type, &key, &fmt));
                if (fmt != Nv12) continue;
                key = FrameSize;
                ulong size;
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong*, int>)V(type)[8])(type, &key, &size));
                StorageWidth = (int)(size >> 32);
                StorageHeight = (int)(uint)size;
                if ((StorageWidth != Width && StorageWidth != ((Width + 15) & ~15)) ||
                    (StorageHeight != Height && StorageHeight != ((Height + 15) & ~15)))
                    throw new InvalidDataException($"복원 영상 크기 오류: {StorageWidth}x{StorageHeight}");
                Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)V(_mft)[16])(_mft, 0, type, 0));
                return;
            }
            finally { Release(type); }
        }
        throw new NotSupportedException("NV12 출력 형식이 없습니다.");
    }

    private void Message(int message)
        => Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int>)V(_mft)[23])(_mft, message, 0));

    private void WaitFor(int expected, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(250)) throw new TimeoutException($"MFT event {expected}");
            nint evt;
            int result = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)V(_events)[3])(_events, 1, &evt);
            // Sleep(1) can consume an entire 60 Hz frame at the default Windows timer resolution.
            if (result == NoEvent) { _eventTimer!.Wait(TimeSpan.TicksPerMillisecond); continue; }
            Check(result);
            try
            {
                int kind, status;
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)V(evt)[33])(evt, &kind));
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)V(evt)[35])(evt, &status));
                Check(status);
                if (kind == expected) return;
                if (kind == InputRequested) _inputCredits++;
            }
            finally { Release(evt); }
        }
    }

    internal byte[] Convert(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (_encode)
        {
            if (_inputCredits > 0) _inputCredits--;
            else WaitFor(InputRequested, token);
        }
        var input = Sample(data.Length, data);
        try
        {
            const long duration = TimeSpan.TicksPerSecond / 60;
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)V(input)[36])(input, _timestamp));
            Check(((delegate* unmanaged[Stdcall]<nint, long, int>)V(input)[38])(input, duration));
            _timestamp += duration;
            Check(((delegate* unmanaged[Stdcall]<nint, int, nint, int, int>)V(_mft)[24])(_mft, 0, input, 0));
        }
        finally { Release(input); }
        if (_encode) WaitFor(OutputReady, token);
        return ReadOutput();
    }

    private byte[] ReadOutput()
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            StreamInfo info;
            Check(((delegate* unmanaged[Stdcall]<nint, int, StreamInfo*, int>)V(_mft)[7])(_mft, 0, &info));
            if (info.Bytes > 16 * 1024 * 1024) throw new InvalidDataException("코덱 버퍼가 너무 큽니다.");
            var output = new Output { Sample = (info.Flags & ProvidesSamples) == 0 ? Sample(info.Bytes, default) : 0 };
            try
            {
                int status;
                var hr = ((delegate* unmanaged[Stdcall]<nint, int, int, Output*, int*, int>)V(_mft)[25])(_mft, 0, 1, &output, &status);
                if (hr == FormatChanged && !_encode) { SetDecoderOutput(); continue; }
                if (hr == NeedInput) return [];
                Check(hr);
                if (output.Sample == 0) throw new InvalidDataException("영상 샘플이 없습니다.");
                nint buffer;
                Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)V(output.Sample)[41])(output.Sample, &buffer));
                try
                {
                    byte* ptr;
                    int length;
                    Check(((delegate* unmanaged[Stdcall]<nint, byte**, int*, int*, int>)V(buffer)[3])(buffer, &ptr, null, &length));
                    try
                    {
                        if (length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException();
                        var bytes = new ReadOnlySpan<byte>(ptr, length);
                        if (_encode) return bytes.ToArray();
                        if (_decoded?.Length != length) _decoded = GC.AllocateUninitializedArray<byte>(length);
                        bytes.CopyTo(_decoded);
                        return _decoded;
                    }
                    finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)V(buffer)[4])(buffer)); }
                }
                finally { Release(buffer); }
            }
            finally { Release(output.Sample); Release(output.Events); }
        }
        throw new InvalidDataException("영상 형식이 계속 변경됩니다.");
    }

    private static nint Sample(int length, ReadOnlySpan<byte> bytes)
    {
        nint sample;
        Check(MFCreateSample(&sample));
        try
        {
            nint buffer;
            Check(MFCreateMemoryBuffer(length, &buffer));
            try
            {
                if (!bytes.IsEmpty)
                {
                    byte* ptr;
                    Check(((delegate* unmanaged[Stdcall]<nint, byte**, int*, int*, int>)V(buffer)[3])(buffer, &ptr, null, null));
                    try { bytes.CopyTo(new Span<byte>(ptr, length)); }
                    finally { Check(((delegate* unmanaged[Stdcall]<nint, int>)V(buffer)[4])(buffer)); }
                    Check(((delegate* unmanaged[Stdcall]<nint, int, int>)V(buffer)[6])(buffer, length));
                }
                Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)V(sample)[42])(sample, buffer));
            }
            finally { Release(buffer); }
            return sample;
        }
        catch { Release(sample); throw; }
    }

    private static nint* V(nint obj) => *(nint**)obj;
    private static void Check(int hr, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (hr < 0) throw new COMException($"{name}: 0x{hr:X8}", hr);
    }
    private static void Release(nint ptr)
    {
        if (ptr != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)V(ptr)[2])(ptr);
    }
    private static void Set(nint attr, Guid key, int value)
        => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, int, int>)V(attr)[21])(attr, &key, value));
    private static void Set(nint attr, Guid key, Guid value)
        => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)V(attr)[24])(attr, &key, &value));
    private static ulong Pair(int a, int b) => ((ulong)a << 32) | (uint)b;
    private static void SetPair(nint attr, Guid key, int a, int b)
        => Check(((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)V(attr)[22])(attr, &key, Pair(a,b)));

    private void CloseCodec()
    {
        if (_activation != 0) ((delegate* unmanaged[Stdcall]<nint, int>)V(_activation)[34])(_activation);
        Release(_events);
        Release(_mft);
        Release(_activation);
        _events = _mft = _activation = 0;
    }

    public void Dispose()
    {
        _eventTimer?.Dispose();
        CloseCodec();
        if (_decoded != null) Array.Clear(_decoded);
        _decoded = null;
        if (_started) MFShutdown();
        _started = false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MediaInfo { internal Guid Major, Sub; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StreamInfo { internal int Flags, Bytes, Alignment; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Output { internal int Id; internal nint Sample; internal int Status; internal nint Events; }

    [LibraryImport("mfplat")] private static partial int MFTEnumEx(Guid category, int flags, MediaInfo* input, MediaInfo* output, nint** items, uint* count);
    [LibraryImport("mfplat")] private static partial int MFStartup(int version, int flags);
    [LibraryImport("mfplat")] private static partial int MFShutdown();
    [LibraryImport("mfplat")] private static partial int MFCreateMediaType(nint* type);
    [LibraryImport("mfplat")] private static partial int MFCreateSample(nint* sample);
    [LibraryImport("mfplat")] private static partial int MFCreateMemoryBuffer(int length, nint* buffer);
    [LibraryImport("ole32")] private static partial int CoCreateInstance(Guid* cls, nint outer, int context, Guid* iid, nint* obj);
}
