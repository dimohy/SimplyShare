using System.Runtime.InteropServices;
using SimplyShare.Core.Transfer;

namespace SimplyShare.AppHost;

// Direct calls through the Windows SDK COM ABI. Owned interfaces are released in reverse
// acquisition order. Only the scaled texture crosses the GPU/CPU boundary.
internal sealed unsafe partial class DesktopDuplication : IDisposable
{
    private const int NotFound = unchecked((int)0x887A0002), Timeout = unchecked((int)0x887A0027);
    private const int VideoSupport = 0x800, BgraSupport = 0x20, SdkVersion = 7;
    private const int Rgba = 28, Bgra = 87, RenderTarget = 0x20, CpuRead = 0x20000;
    private static readonly Guid FactoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid OutputId = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid TextureId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid VideoDeviceId = new("10ec4d5b-975a-4689-b9e4-d0aac30fe333");
    private static readonly Guid VideoContextId = new("61f21c45-3c0e-4a74-9cea-67100d9ad5e4");
    private readonly Stack<nint> _owned = new();
    private nint _duplicate, _context, _device, _videoDevice, _videoContext;
    private nint _enumerator, _processor, _output, _outputView, _readback;
    private int _width, _height, _format;

    internal DesktopDuplication()
    {
        try
        {
            Guid factoryId = FactoryId;
            nint factory;
            Check(CreateDXGIFactory1(&factoryId, &factory));
            Own(factory);
            for (int i = 0; ; i++)
            {
                // IDXGIFactory1::EnumAdapters1, IDXGIAdapter::EnumOutputs.
                var adapter = Enumerate(factory, 12, i);
                if (adapter == 0) break;
                Own(adapter);
                for (int j = 0; ; j++)
                {
                    var output = Enumerate(adapter, 7, j);
                    if (output == 0) break;
                    Own(output);
                    OutputDescription desc;
                    Check(((delegate* unmanaged[Stdcall]<nint, OutputDescription*, int>)Table(output)[7])(output, &desc));
                    if (desc.Attached == 0 || desc.Left != 0 || desc.Top != 0) continue;
                    if (desc.Rotation > 1) throw new NotSupportedException("회전된 모니터에서는 호환 캡처를 사용합니다.");
                    Initialize(adapter, output, desc.Right, desc.Bottom);
                    return;
                }
            }
            throw new NotSupportedException("DXGI 주 모니터를 찾을 수 없습니다.");
        }
        catch { Dispose(); throw; }
    }

    private void Initialize(nint adapter, nint output, int width, int height)
    {
        nint device, context;
        Check(D3D11CreateDevice(adapter, 0, 0, VideoSupport | BgraSupport, null, 0, SdkVersion, &device, null, &context));
        _device = Own(device);
        _context = Own(context);
        var output1 = Own(Query(output, OutputId));
        nint value;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Table(output1)[22])(output1, device, &value));
        _duplicate = Own(value);
        _videoDevice = Own(Query(device, VideoDeviceId));
        _videoContext = Own(Query(context, VideoContextId));
        var scale = Math.Min(1d, Math.Min((double)ScreenFrame.MaxWidth / width, (double)ScreenFrame.MaxHeight / height));
        _width = Math.Max(2, (int)Math.Round(width * scale) & ~1);
        _height = Math.Max(2, (int)Math.Round(height * scale) & ~1);
        // D3D11_VIDEO_PROCESSOR_CONTENT_DESC: progressive, rational frame rates, optimal speed.
        int* content = stackalloc int[] { 0, 60, 1, width, height, 60, 1, _width, _height, 1 };
        Check(((delegate* unmanaged[Stdcall]<nint, int*, nint*, int>)Table(_videoDevice)[10])(_videoDevice, content, &value));
        _enumerator = Own(value);
        int flags;
        Check(((delegate* unmanaged[Stdcall]<nint, int, int*, int>)Table(_enumerator)[8])(_enumerator, Rgba, &flags));
        _format = (flags & 2) != 0 ? Rgba : Bgra;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)Table(_videoDevice)[4])(_videoDevice, _enumerator, 0, &value));
        _processor = Own(value);
        _output = Texture(RenderTarget, 0);
        _readback = Texture(0, CpuRead);
        int* desc = stackalloc int[] { 1, 0, 0, 0 };
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int*, nint*, int>)Table(_videoDevice)[9])(
            _videoDevice, _output, _enumerator, desc, &value));
        _outputView = Own(value);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, void>)Table(_videoContext)[37])(_videoContext, _processor, 0, 0);
        int* src = stackalloc int[] { 0, 0, width, height };
        int* dst = stackalloc int[] { 0, 0, _width, _height };
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int*, void>)Table(_videoContext)[30])(_videoContext, _processor, 0, 1, src);
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int*, void>)Table(_videoContext)[31])(_videoContext, _processor, 0, 1, dst);
    }

    private nint Texture(int bind, int cpu)
    {
        // D3D11_TEXTURE2D_DESC, staging only for CPU readback.
        int* desc = stackalloc int[] { _width, _height, 1, 1, _format, 1, 0, cpu == 0 ? 0 : 3, bind, cpu, 0 };
        nint texture;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, nint, nint*, int>)Table(_device)[5])(_device, desc, 0, &texture));
        return Own(texture);
    }

    internal ScreenFrame? Next(byte[]? reuse)
    {
        FrameInfo info;
        nint surface;
        var result = ((delegate* unmanaged[Stdcall]<nint, int, FrameInfo*, nint*, int>)Table(_duplicate)[8])(
            _duplicate, 32, &info, &surface);
        if (result == Timeout) return null;
        Check(result);
        nint texture = 0, input = 0;
        try
        {
            if (info.LastPresentTime == 0) return null;
            texture = Query(surface, TextureId);
            int* desc = stackalloc int[] { 0, 1, 0, 0 };
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int*, nint*, int>)Table(_videoDevice)[8])(
                _videoDevice, texture, _enumerator, desc, &input));
            var stream = new VideoStream { Enabled = 1, Input = input };
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int, int, VideoStream*, int>)Table(_videoContext)[53])(
                _videoContext, _processor, _outputView, 0, 1, &stream));
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Table(_context)[47])(_context, _readback, _output);
        }
        finally
        {
            Release(input);
            Release(texture);
            Release(surface);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Table(_duplicate)[14])(_duplicate));
        }
        MappedResource map;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, MappedResource*, int>)Table(_context)[14])(
            _context, _readback, 0, 1, 0, &map));
        try
        {
            var length = _width * _height * 4;
            var pixels = reuse?.Length == length ? reuse : GC.AllocateUninitializedArray<byte>(length);
            for (int y = 0; y < _height; y++)
                new ReadOnlySpan<byte>(map.Data + y * map.Pitch, _width * 4).CopyTo(pixels.AsSpan(y * _width * 4));
            var rgba = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
            if (_format == Bgra)
                for (int i = 0; i < rgba.Length; i++)
                {
                    uint c = rgba[i];
                    rgba[i] = 0xff000000u | (c & 0xff00) | ((c & 255) << 16) | ((c >> 16) & 255);
                }
            else
                for (int i = 0; i < rgba.Length; i++) rgba[i] |= 0xff000000u;
            return new(_width, _height, pixels);
        }
        finally { ((delegate* unmanaged[Stdcall]<nint, nint, int, void>)Table(_context)[15])(_context, _readback, 0); }
    }

    private nint Own(nint ptr) { _owned.Push(ptr); return ptr; }
    public void Dispose() { while (_owned.TryPop(out var ptr)) Release(ptr); }
    private static nint* Table(nint obj) => *(nint**)obj;
    private static void Check(int hr) { if (hr < 0) throw new COMException($"DXGI 0x{hr:X8}", hr); }
    private static void Release(nint ptr)
    {
        if (ptr != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Table(ptr)[2])(ptr);
    }
    private static nint Query(nint obj, Guid iid)
    {
        nint value;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Table(obj)[0])(obj, &iid, &value));
        return value;
    }
    private static nint Enumerate(nint obj, int slot, int index)
    {
        nint value;
        var hr = ((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)Table(obj)[slot])(obj, index, &value);
        if (hr == NotFound) return 0;
        Check(hr);
        return value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDescription
    {
        internal fixed char Name[32];
        internal int Left, Top, Right, Bottom, Attached, Rotation;
        internal nint Monitor;
    }
    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct FrameInfo { internal long LastPresentTime; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MappedResource { internal byte* Data; internal int Pitch, Depth; }
    [StructLayout(LayoutKind.Sequential)]
    private struct VideoStream
    {
        internal int Enabled, Index, InputIndex, Past, Future;
        internal nint PastSurfaces, Input, FutureSurfaces, RightPast, RightInput, RightFuture;
    }
    [LibraryImport("dxgi")] private static partial int CreateDXGIFactory1(Guid* id, nint* factory);
    [LibraryImport("d3d11")] private static partial int D3D11CreateDevice(nint adapter, int type, nint software, int flags,
        int* levels, int count, int sdk, nint* device, int* chosen, nint* context);
}
