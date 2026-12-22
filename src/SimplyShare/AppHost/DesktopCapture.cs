using System.ComponentModel;
using System.Runtime.InteropServices;
using SimplyShare.Core.Transfer;

namespace SimplyShare.AppHost;

internal static partial class DesktopCapture
{
    private const int ScreenWidth = 0, ScreenHeight = 1, Halftone = 4;
    private const uint SourceCopy = 0x00CC0020;

    internal static unsafe ScreenFrame Capture()
    {
        int w = GetSystemMetrics(ScreenWidth), h = GetSystemMetrics(ScreenHeight);
        if (w <= 0 || h <= 0) throw new InvalidOperationException("주 모니터를 찾을 수 없습니다.");
        var scale = Math.Min(1, Math.Min((double)ScreenFrame.MaxWidth / w, (double)ScreenFrame.MaxHeight / h));
        int width = Math.Max(1, (int)Math.Round(w * scale)), height = Math.Max(1, (int)Math.Round(h * scale));
        var info = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = width, Height = -height, Planes = 1, Bits = 32 };
        var source = GetDC(0);
        if (source == 0) throw new Win32Exception();
        nint dest = 0, bitmap = 0, previous = 0;
        try
        {
            dest = CreateCompatibleDC(source);
            if (dest == 0) throw new Win32Exception();
            bitmap = CreateDIBSection(dest, ref info, 0, out var address, 0, 0);
            if (bitmap == 0 || address == 0) throw new Win32Exception();
            previous = SelectObject(dest, bitmap);
            if (previous == 0 || SetStretchBltMode(dest, Halftone) == 0 ||
                StretchBlt(dest, 0, 0, width, height, source, 0, 0, w, h, SourceCopy) == 0 || GdiFlush() == 0)
                throw new Win32Exception();

            var pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
            var bgra = new ReadOnlySpan<byte>((void*)address, pixels.Length);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = bgra[i + 2];
                pixels[i + 1] = bgra[i + 1];
                pixels[i + 2] = bgra[i];
                pixels[i + 3] = 255;
            }
            return new(width, height, pixels);
        }
        finally
        {
            if (previous != 0) SelectObject(dest, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (dest != 0) DeleteDC(dest);
            ReleaseDC(0, source);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, Bits;
        internal uint Compression, Bytes;
        internal int XResolution, YResolution;
        internal uint Colors, Important;
    }

    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] private static partial nint GetDC(nint window);
    [LibraryImport("user32")] private static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("gdi32")] private static partial nint CreateCompatibleDC(nint source);
    [LibraryImport("gdi32")] private static partial nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage, out nint address, nint section, uint offset);
    [LibraryImport("gdi32")] private static partial nint SelectObject(nint dc, nint obj);
    [LibraryImport("gdi32")] private static partial int SetStretchBltMode(nint dc, int mode);
    [LibraryImport("gdi32", SetLastError = true)] private static partial int StretchBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, int sw, int sh, uint op);
    [LibraryImport("gdi32")] private static partial int GdiFlush();
    [LibraryImport("gdi32")] private static partial int DeleteObject(nint obj);
    [LibraryImport("gdi32")] private static partial int DeleteDC(nint dc);
}
