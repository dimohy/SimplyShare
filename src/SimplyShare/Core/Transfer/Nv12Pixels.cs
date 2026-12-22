using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SimplyShare.Core.Transfer;

// BT.601 studio range. Each pair of rows shares one interleaved chroma row.
internal static class Nv12Pixels
{
    private static readonly Vector256<int> ByteMask = Vector256.Create(255);
    private static readonly Vector256<int> Adjacent = Vector256.Create(1, 0, 3, 2, 5, 4, 7, 6);
    private static readonly Vector256<byte> LumaOrder = Vector256.Create(
        Vector128.Create((byte)0, 4, 8, 12, 16, 20, 24, 28, 255, 255, 255, 255, 255, 255, 255, 255), Vector128<byte>.AllBitsSet);
    private static readonly Vector256<byte> ChromaOrder = Vector256.Create(
        Vector128.Create((byte)0, 1, 8, 9, 16, 17, 24, 25, 255, 255, 255, 255, 255, 255, 255, 255), Vector128<byte>.AllBitsSet);
    private static readonly Vector128<byte> Repeat = Vector128.Create(
        (byte)0, 0, 2, 2, 4, 4, 6, 6, 255, 255, 255, 255, 255, 255, 255, 255);

    internal static void Encode(ScreenFrame frame, Span<byte> output)
    {
        int w = frame.Width, h = frame.Height;
        if (((w | h) & 1) != 0 || output.Length < w*h*3/2) throw new InvalidDataException();
        var source = MemoryMarshal.Cast<byte, int>(frame.Pixels.AsSpan());
        for (int y = 0; y < h; y += 2)
        {
            int top = y*w, chroma = w*h + top/2;
            int x = 0;
            if (Avx2.IsSupported)
            {
                for (; x <= w - 8; x += 8)
                {
                    var a = Vector256.LoadUnsafe(ref source[top+x]);
                    var b = Vector256.LoadUnsafe(ref source[top+w+x]);
                    var r = a & ByteMask;
                    var g = (a >> 8) & ByteMask;
                    var blue = (a >> 16) & ByteMask;
                    var r2 = b & ByteMask;
                    var g2 = (b >> 8) & ByteMask;
                    var b2 = (b >> 16) & ByteMask;
                    Luma(r, g, blue, ref output[top+x]);
                    Luma(r2, g2, b2, ref output[top+w+x]);
                    r = Average(r + r2);
                    g = Average(g + g2);
                    blue = Average(blue + b2);
                    var u = ((blue*112 - r*38 - g*74 + Vector256.Create(32896)) >> 8);
                    var v = ((r*112 - g*94 - blue*18 + Vector256.Create(32896)) >> 8);
                    var uv = Vector256.Shuffle((u | (v << 8)).AsByte(), ChromaOrder);
                    Unsafe.WriteUnaligned(ref output[chroma+x], uv.AsUInt64().GetElement(0));
                }
            }
            for (; x < w; x += 2)
            {
                int r = 0, g = 0, b = 0;
                for (int i = 0; i < 4; i++)
                {
                    int pos = top + x + (i & 1) + (i >> 1)*w;
                    int p = source[pos], red = p & 255, green = (p >> 8) & 255, blue = (p >> 16) & 255;
                    output[pos] = (byte)((red*66 + green*129 + blue*25 + 4224) >> 8);
                    r += red; g += green; b += blue;
                }
                r = (r+2)/4; g = (g+2)/4; b = (b+2)/4;
                output[chroma+x] = (byte)((b*112 - r*38 - g*74 + 32896) >> 8);
                output[chroma+x+1] = (byte)((r*112 - g*94 - b*18 + 32896) >> 8);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Average(Vector256<int> pair)
        => (pair + Vector256.Shuffle(pair, Adjacent) + Vector256.Create(2)) >> 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Luma(Vector256<int> r, Vector256<int> g, Vector256<int> b, ref byte dst)
    {
        var y = (r*66 + g*129 + b*25 + Vector256.Create(4224)) >> 8;
        Unsafe.WriteUnaligned(ref dst, Vector256.Shuffle(y.AsByte(), LumaOrder).AsUInt64().GetElement(0));
    }

    internal static ScreenFrame Decode(byte[] nv, int pitch, int rows, int width, int height, ScreenBuffers? buffers = null)
    {
        if (pitch < width || rows < height || nv.Length < pitch*rows*3/2) throw new InvalidDataException();
        var pixels = buffers?.Next(width * height * 4) ?? GC.AllocateUninitializedArray<byte>(width * height * 4);
        var dst = MemoryMarshal.Cast<byte, int>(pixels.AsSpan());
        for (int y = 0; y < height; y++)
        {
            int src = y * pitch;
            int chroma = (rows + y/2)*pitch;
            int x = 0;
            if (Avx2.IsSupported)
            {
                for (; x <= width - 8; x += 8)
                {
                    var bytes = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref nv[src+x])).AsByte();
                    var uv = Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(ref nv[chroma+x])).AsByte();
                    var luma = (Avx2.ConvertToVector256Int32(bytes) - Vector256.Create(16))*298 + Vector256.Create(128);
                    var u = Avx2.ConvertToVector256Int32(Vector128.Shuffle(uv, Repeat)) - Vector256.Create(128);
                    var v = Avx2.ConvertToVector256Int32(Vector128.Shuffle(uv, Repeat + Vector128.Create((byte)1))) - Vector256.Create(128);
                    var rgb = Clip(luma + v*409) | (Clip(luma - u*100 - v*208) << 8) |
                        (Clip(luma + u*516) << 16) | Vector256.Create(-16777216);
                    rgb.StoreUnsafe(ref dst[y*width+x]);
                }
            }
            for (; x < width; x++)
            {
                int luma = (nv[src+x]-16)*298+128, u = nv[chroma+(x&~1)]-128, v = nv[chroma+(x|1)]-128;
                dst[y*width+x] = Math.Clamp((luma+v*409)>>8,0,255) |
                    (Math.Clamp((luma-u*100-v*208)>>8,0,255)<<8) | (Math.Clamp((luma+u*516)>>8,0,255)<<16) | -16777216;
            }
        }
        return new(width, height, pixels);
    }

    private static Vector256<int> Clip(Vector256<int> value)
        => Vector256.Clamp(value >> 8, Vector256<int>.Zero, ByteMask);
}
