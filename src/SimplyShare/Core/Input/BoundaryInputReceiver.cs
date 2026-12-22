using System.Drawing;
using SimplyShare.Models;

namespace SimplyShare.Core.Input;

// Edge control has no viewer to generate a final mouse/key up when a peer leaves.
// Bind queued input to one grant so old events cannot replay after reconnection.
internal sealed class BoundaryInputReceiver(Action<IReadOnlyList<InputEvent>> inject)
{
    private readonly Lock _gate = new();
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private readonly List<InputEvent> _accepted = [];
    private Point? _position;
    private int _generation;
    internal int Generation => Volatile.Read(ref _generation);

    internal bool Receive(int generation, IReadOnlyList<InputEvent> events, Func<bool> allowed)
        => Receive(generation, events, allowed, null, default, out _);

    internal bool Receive(int generation, IReadOnlyList<InputEvent> events, Func<bool> allowed,
        MonitorBoundary? boundary, Rectangle desktop, out ushort? returnAt)
    {
        returnAt = null;
        lock (_gate)
        {
            if (_generation != generation || !allowed()) return false;
            _accepted.Clear();
            foreach (var item in events)
            {
                if (boundary is { } edge)
                {
                    if (item.Kind == InputEventKind.BoundaryEnter)
                    {
                        if (_position != null || (uint)item.Arg1 > ushort.MaxValue) continue;
                        _position = edge.Landing((ushort)item.Arg1);
                        _accepted.Add(new() { Kind = InputEventKind.MouseMove, DesktopPosition = _position });
                        continue;
                    }
                    // Ignore movement, buttons and keys left in flight after a return.
                    if (_position is not { } cursor) continue;
                    if (item.Kind == InputEventKind.MouseMove)
                    {
                        int x = (int)Math.Clamp((long)cursor.X + item.Arg1, desktop.Left, desktop.Right - 1);
                        int y = (int)Math.Clamp((long)cursor.Y + item.Arg2, desktop.Top, desktop.Bottom - 1);
                        _position = new Point(x, y);
                        _accepted.Add(item with { DesktopPosition = _position });
                        if (edge.Crossed(x, y, item.Arg1, item.Arg2))
                        {
                            returnAt = edge.Position(x, y);
                            break;
                        }
                        continue;
                    }
                }
                int code = item.Arg1;
                switch (item.Kind)
                {
                    case InputEventKind.MouseMove:
                    case InputEventKind.MouseWheel when code is >= short.MinValue and <= short.MaxValue:
                    case InputEventKind.MouseDown when code is >= 1 and <= 3 && _buttons.Add(code):
                    case InputEventKind.MouseUp when _buttons.Remove(code):
                    case InputEventKind.KeyUp when _keys.Remove(code):
                        break;
                    case InputEventKind.KeyDown when code is >= 8 and <= 254:
                        _keys.Add(code); // Key repeat is intentional.
                        break;
                    default:
                        continue;
                }
                _accepted.Add(item);
            }
            if (_accepted.Count == 0) return false;
            inject(_accepted);
            return true;
        }
    }

    internal void Release()
    {
        lock (_gate)
        {
            Interlocked.Increment(ref _generation);
            _position = null;
            _accepted.Clear();
            foreach (int key in _keys) _accepted.Add(new() { Kind = InputEventKind.KeyUp, Arg1 = key });
            foreach (int button in _buttons) _accepted.Add(new() { Kind = InputEventKind.MouseUp, Arg1 = button });
            _keys.Clear();
            _buttons.Clear();
            if (_accepted.Count != 0) inject(_accepted);
        }
    }
}
