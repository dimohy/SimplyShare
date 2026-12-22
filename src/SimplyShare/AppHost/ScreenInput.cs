using System.Runtime.InteropServices;
using Duxel.Core;
using SimplyShare.Models;

namespace SimplyShare.AppHost;

// Only messages sent to the foreground viewer are forwarded. Coordinates are
// relative to the displayed image, not the client area or its letterbox bars.
internal sealed partial class ScreenInput(Func<bool> canControl, Action<InputEvent> post, Action changed)
{
    private const uint KillFocus = 0x08, CancelMode = 0x1F, CaptureChanged = 0x215, Size = 5;
    private const uint Move = 0x200, LeftDown = 0x201, MiddleDouble = 0x209, Wheel = 0x20A;
    private const uint KeyDown = 0x100, KeyUp = 0x101, SysKeyDown = 0x104, SysKeyUp = 0x105;
    private const int Escape = 0x1B;
    private readonly Lock _gate = new();
    private nint _handle;
    private UiRect _image;
    private int _buttons;
    private volatile bool _active;
    internal bool Active => _active;

    internal static UiRect Fit(UiRect area, int width, int height)
    {
        var scale = Math.Min(area.Width / width, area.Height / height);
        var w = MathF.Round(width * scale);
        var h = MathF.Round(height * scale);
        return new(area.X + MathF.Floor((area.Width - w) / 2), area.Y + MathF.Floor((area.Height - h) / 2), w, h);
    }

    internal void Arrange(nint window, UiRect canvas, UiRect image)
    {
        if (window != 0 && GetClientRect(window, out var client) != 0 && canvas.Width > 0 && canvas.Height > 0)
        {
            var x = client.Right / canvas.Width;
            var y = client.Bottom / canvas.Height;
            image = new((image.X - canvas.X) * x, (image.Y - canvas.Y) * y, image.Width * x, image.Height * y);
        }
        lock (_gate)
        {
            _handle = window;
            _image = image;
            if (image.Width <= 0 || !canControl()) Leave();
        }
    }

    internal void Leave()
    {
        lock (_gate)
        {
            if (!_active) return;
            _active = false;
            _buttons = 0;
            if (_handle != 0 && GetCapture() == _handle) ReleaseCapture();
            post(new() { Kind = InputEventKind.ScreenLeave });
            changed();
        }
    }

    internal bool Handle(uint message, nuint w, nint l)
    {
        if (message is not (KillFocus or CancelMode or CaptureChanged or Size or
            >= KeyDown and <= 0x109 or >= Move and <= Wheel)) return false;
        lock (_gate)
        {
            if (message is KillFocus or CancelMode or Size || (message == CaptureChanged && _buttons != 0)
                || !canControl() || (_handle != 0 && GetForegroundWindow() != _handle))
            {
                Leave();
                if (message == Size) _image = default;
                return false;
            }
            if (message is >= KeyDown and <= 0x109)
            {
                if (!_active) return false;
                if ((int)w == Escape || (message == SysKeyDown && (int)w == 0x73))
                {
                    Leave();
                    return (int)w == Escape;
                }
                if (message is KeyDown or KeyUp or SysKeyDown or SysKeyUp)
                    post(new() { Kind = message is KeyDown or SysKeyDown ? InputEventKind.ScreenKeyDown :
                        InputEventKind.ScreenKeyUp, Arg1 = (int)w });
                return true;
            }
            if (message is < Move or > Wheel) return false;
            var p = new Point { X = (short)(int)l, Y = (short)((int)l >> 16) };
            if (message == Wheel && _handle != 0 && ScreenToClient(_handle, ref p) == 0) return false;
            return Pointer(message, p.X, p.Y, (short)(w >> 16));
        }
    }

    private bool Pointer(uint message, int x, int y, int wheel)
    {
        var inside = x >= _image.X && y >= _image.Y && x < _image.X + _image.Width && y < _image.Y + _image.Height;
        var button = message is >= LeftDown and <= MiddleDouble ? (int)(message - LeftDown) / 3 + 1 : 0;
        var down = button != 0 && (message - LeftDown) % 3 != 1;
        if (!inside && _buttons == 0)
        {
            if (down || message == Wheel) Leave();
            return false;
        }
        if (down)
        {
            if (!_active) { _active = true; changed(); }
            if (_buttons == 0 && _handle != 0) SetCapture(_handle);
            _buttons |= 1 << button;
        }
        if (!_active) return false;
        if (button != 0 && !down)
        {
            if ((_buttons & (1 << button)) == 0) return false;
            _buttons &= ~(1 << button);
            if (_buttons == 0 && _handle != 0 && GetCapture() == _handle) ReleaseCapture();
        }
        static int Normalize(float value, float size) =>
            (int)MathF.Round(Math.Clamp(value / MathF.Max(1, size - 1), 0, 1) * ushort.MaxValue);
        post(new()
        {
            Kind = message == Move ? InputEventKind.ScreenMove : message == Wheel ? InputEventKind.ScreenWheel :
                down ? InputEventKind.ScreenDown : InputEventKind.ScreenUp,
            Arg1 = Normalize(x - _image.X, _image.Width),
            Arg2 = Normalize(y - _image.Y, _image.Height),
            Arg3 = message == Wheel ? wheel : button
        });
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }

    [LibraryImport("user32")] private static partial int GetClientRect(nint hwnd, out Rect rect);
    [LibraryImport("user32")] private static partial int ScreenToClient(nint hwnd, ref Point point);
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static partial nint GetCapture();
    [LibraryImport("user32")] private static partial nint SetCapture(nint hwnd);
    [LibraryImport("user32")] private static partial int ReleaseCapture();
}
