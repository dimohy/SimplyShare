using System.Drawing;
using SimplyShare.Models;

namespace SimplyShare.Core.Input;

// DeviceSession owns consent and the QUIC session. Only this adapter interacts
// with the local Windows input desktop. Never release another session's cursor.
internal interface IInputDesktop : IDisposable
{
    Point? Position { get; }
    Rectangle Monitor { get; }
    void Start(LocalInputHandlers handlers, bool keyboardOnly = false);
    void Stop();
    void Capture(MonitorBoundary edge);
    void Release();
    void Reposition(Point point);
}

internal sealed record LocalInputHandlers(Action<int, int> Move, Action<int, bool> Button,
    Action<int> Wheel, Action<int, bool> Key, Func<bool> BlockLocal);

internal sealed class InputDesktop : IInputDesktop
{
    private readonly RawInputHook _raw = new();
    private readonly GlobalInputHook _global = new();
    private readonly Lock _gate = new();
    private volatile LocalInputHandlers? _handlers;
    private Timer? _timer;

    internal InputDesktop()
    {
        _raw.MouseDelta += (dx, dy) => _handlers?.Move(dx, dy);
        _raw.MouseWheel += delta => _handlers?.Wheel(delta);
        _raw.MouseDown += button => _handlers?.Button(button, true);
        _raw.MouseUp += button => _handlers?.Button(button, false);
        _raw.KeyDown += key => _handlers?.Key(key, true);
        _raw.KeyUp += key => _handlers?.Key(key, false);
        _global.ShouldBlockInput = () => _handlers?.BlockLocal() == true;
    }

    public Point? Position => NativeCursor.TryGetCursorPosition(out int x, out int y) ? new Point(x, y) : null;
    public Rectangle Monitor => Position is { } p ? ScreenInfo.GetMonitorBoundsFromPoint(p.X, p.Y) : ScreenInfo.PrimaryMonitorBounds;

    public void Start(LocalInputHandlers handlers, bool keyboardOnly = false)
    {
        _handlers = handlers;
        _raw.Start(keyboardOnly);
        if (!keyboardOnly) _global.Start();
    }

    public void Stop()
    {
        _handlers = null;
        _raw.Stop();
        _global.Stop();
        Release();
    }

    public void Capture(MonitorBoundary edge)
    {
        lock (_gate)
        {
            if (_timer != null || _handlers?.BlockLocal() != true) return;
            CursorClipper.ClipToEdge(edge.Bounds, edge.Side);
            CursorVisibility.Hide();
            _timer = new Timer(_ =>
            {
                if (_handlers?.BlockLocal() == true) NativeCursor.ClearCursorHandle();
            }, null, 0, 16);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            if (_timer == null) return;
            _timer.Dispose();
            _timer = null;
            CursorClipper.Release();
            CursorVisibility.Show();
        }
    }

    public void Reposition(Point point) =>
        InputInjector.Inject(new() { Kind = InputEventKind.MouseMove, DesktopPosition = point });

    public void Dispose()
    {
        Stop();
        _raw.Dispose();
        _global.Dispose();
    }
}
