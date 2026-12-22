using SimplyShare.Models;

namespace SimplyShare.Core.Input;

// Only a click in the viewer starts a sequence. Releases belong to that same
// sequence, so revocation cannot leave modifiers or a drag held down.
internal sealed class ScreenInputReceiver(Action<IReadOnlyList<InputEvent>> inject)
{
    private readonly Lock _gate = new();
    private readonly HashSet<int> _keys = [];
    private readonly HashSet<int> _buttons = [];
    private volatile bool _active;
    internal bool Active => _active;

    internal void Receive(InputEvent packet, Func<bool> allowed)
    {
        lock (_gate)
        {
            if (packet.Kind == InputEventKind.ScreenLeave || !allowed())
            {
                Release();
                return;
            }
            if (!_active && packet.Kind != InputEventKind.ScreenDown) return;
            int x = packet.Arg1, y = packet.Arg2, value = packet.Arg3;
            if (packet.Kind is InputEventKind.ScreenKeyDown or InputEventKind.ScreenKeyUp)
            {
                if (x is < 8 or > 254 or 0x1B) return;
                var down = packet.Kind == InputEventKind.ScreenKeyDown;
                if (down) _keys.Add(x);
                else if (!_keys.Remove(x)) return;
                inject([new() { Kind = down ? InputEventKind.KeyDown : InputEventKind.KeyUp, Arg1 = x }]);
                return;
            }
            if ((uint)x > ushort.MaxValue || (uint)y > ushort.MaxValue) return;
            var move = new InputEvent { Kind = InputEventKind.ScreenMove, Arg1 = x, Arg2 = y };
            switch (packet.Kind)
            {
                case InputEventKind.ScreenDown when value is >= 1 and <= 3 && _buttons.Add(value):
                    _active = true;
                    inject([move, new() { Kind = InputEventKind.MouseDown, Arg1 = value }]);
                    break;
                case InputEventKind.ScreenUp when _buttons.Remove(value):
                    inject([move, new() { Kind = InputEventKind.MouseUp, Arg1 = value }]);
                    break;
                case InputEventKind.ScreenWheel when value is >= short.MinValue and <= short.MaxValue:
                    inject([move, new() { Kind = InputEventKind.MouseWheel, Arg1 = value }]);
                    break;
                case InputEventKind.ScreenMove:
                    inject([move]);
                    break;
            }
        }
    }

    internal void Release()
    {
        lock (_gate)
        {
            if (!_active) return;
            _active = false;
            foreach (int key in _keys) inject([new() { Kind = InputEventKind.KeyUp, Arg1 = key }]);
            foreach (int button in _buttons) inject([new() { Kind = InputEventKind.MouseUp, Arg1 = button }]);
            _keys.Clear();
            _buttons.Clear();
        }
    }
}
