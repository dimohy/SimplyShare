using System.Drawing;
using SimplyShare.Models;

namespace SimplyShare.Core.Input;

// Only the fraction along the edge crosses the wire. Monitor origins, DPI and
// desktop layouts are local to each machine.
internal readonly record struct MonitorBoundary(Rectangle Bounds, BoundarySide Side)
{
    private const int Inset = 3;
    private bool Vertical => Side is BoundarySide.Left or BoundarySide.Right;

    internal bool Crossed(int x, int y, int dx, int dy) => Side switch
    {
        BoundarySide.Right => dx > 0 && x >= Bounds.Right - 1 && y >= Bounds.Top && y < Bounds.Bottom,
        BoundarySide.Left => dx < 0 && x <= Bounds.Left && y >= Bounds.Top && y < Bounds.Bottom,
        BoundarySide.Top => dy < 0 && y <= Bounds.Top && x >= Bounds.Left && x < Bounds.Right,
        BoundarySide.Bottom => dy > 0 && y >= Bounds.Bottom - 1 && x >= Bounds.Left && x < Bounds.Right,
        _ => false
    };

    internal ushort Position(int x, int y)
    {
        int offset = Vertical ? y - Bounds.Top : x - Bounds.Left;
        int last = Math.Max(1, (Vertical ? Bounds.Height : Bounds.Width) - 1);
        return (ushort)Math.Round(Math.Clamp(offset, 0, last) * (double)ushort.MaxValue / last);
    }

    internal Point Landing(ushort position)
    {
        // Start just inside the joined edge so cursor jitter cannot bounce back.
        int Scale(int length) => (int)Math.Round((length - 1) * (double)position / ushort.MaxValue);
        return Vertical
            ? new(Side == BoundarySide.Left ? Bounds.Left + Inset : Bounds.Right - 1 - Inset,
                Bounds.Top + Scale(Bounds.Height))
            : new(Bounds.Left + Scale(Bounds.Width),
                Side == BoundarySide.Top ? Bounds.Top + Inset : Bounds.Bottom - 1 - Inset);
    }
}
