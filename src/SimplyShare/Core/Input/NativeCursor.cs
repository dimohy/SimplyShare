using System.Runtime.InteropServices;
using SimplyShare.Core.Transfer;

namespace SimplyShare.Core.Input;

internal static class NativeCursor
{
    public static bool TryGetCursorPosition(out int x, out int y)
    {
        if (GetCursorPos(out var pt))
        {
            x = pt.x;
            y = pt.y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    internal static ScreenPointer? OnPrimary()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info) || info.Flags != 1) return null;
        var screen = ScreenInfo.PrimaryMonitorBounds;
        if (!screen.Contains(info.Point.x, info.Point.y)) return null;
        static ushort Coordinate(int value, int length) => (ushort)Math.Round(value * (double)ushort.MaxValue / Math.Max(1, length - 1));
        return new(Coordinate(info.Point.x - screen.Left, screen.Width), Coordinate(info.Point.y - screen.Top, screen.Height));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size, Flags;
        public nint Handle;
        public POINT Point;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    public static void ClearCursorHandle()
    {
        _ = SetCursor(nint.Zero);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);
}
