using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using SimplyShare.AppHost;
using SimplyShare.Core.Input;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;

// Explicit, interactive test only. No global input observer. The receiver is a
// short-lived window with two disposable edit controls owned by the test.
internal sealed class NativeInputChecks
{
    // Two processes on one machine share a single Windows cursor. Simulate
    // only the sending computer's physical desktop and keep both application
    // sessions, the transport, and the receiving Windows desktop real.
    internal sealed class SourceDesktop : IInputDesktop
    {
        public Rectangle Monitor => new(-1920, -1080, 1920, 1080);
        public Point? Position { get; set; } = new Point(-1, -540);
        internal LocalInputHandlers? Handlers { get; private set; }
        internal bool Captured { get; private set; }
        public void Start(LocalInputHandlers handlers, bool keyboardOnly = false) => Handlers = handlers;
        public void Stop() { Handlers = null; Release(); }
        public void Capture(MonitorBoundary edge)
        {
            if (edge != new MonitorBoundary(Monitor, BoundarySide.Right) || Handlers?.BlockLocal() != true)
                throw new InvalidOperationException("Incorrect input capture");
            Captured = true;
        }
        public void Release() => Captured = false;
        public void Reposition(Point point) => Position = point;
        public void Dispose() => Stop();
    }

    private const uint KeyDown = 0x100, KeyUp = 0x101, Char = 0x102, Move = 0x200,
        LeftDown = 0x201, LeftUp = 0x202, RightDown = 0x204, RightUp = 0x205, Wheel = 0x20A;
    private const int Seven = 0x37, Right = 0x27, F15 = 0x7E, Escape = 0x1B, Close = 0x10;
    private readonly TaskCompletionSource<nint> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentQueue<Message> _observed = new();
    private readonly Rectangle _bounds = ScreenInfo.PrimaryMonitorBounds;
    private readonly Point _start, _end;
    private nint _window;
    private nint _first, _second, _clicked;
    private int _pointerMessages;

    private NativeInputChecks()
    {
        int x = _bounds.Width / 2, y = _bounds.Height / 2;
        _start = new(x - 58, y - 32);
        _end = new(x + 61, y + 24);
    }

    private void RunWindow()
    {
        const int width = 500, height = 280;
        // A flat button is a reliable hit target. WindowFromPoint can skip a
        // static text label and return the unrelated window underneath.
        nint hwnd = CreateWindowExW(0x88, "BUTTON", "SimplyShare   ·   마우스와 키보드 입력 확인 중",
            0x92008000, (_bounds.Width - width) / 2, (_bounds.Height - height) / 2, width, height, 0, 0, 0, 0);
        if (hwnd == 0) { _ready.TrySetException(new Win32Exception()); return; }
        try
        {
            _first = CreateWindowExW(0x200, "EDIT", "", 0x50000080, 18, 18, 202, 36, hwnd, 0, 0, 0);
            _second = CreateWindowExW(0x200, "EDIT", "", 0x50000080, 270, height - 54, 202, 36, hwnd, 0, 0, 0);
            if (_first == 0 || _second == 0) throw new Win32Exception();
            Duxel.Windows.App.DuxelWindowsApp.RestoreWindow(hwnd);
            SetFocus(hwnd);
            GetWindowRect(hwnd, out var rectangle);
            Console.WriteLine($"Test window foreground={GetForegroundWindow() == hwnd} bounds={_bounds.Size} testRect=({rectangle.Left},{rectangle.Top})-({rectangle.Right},{rectangle.Bottom})");
            _ready.TrySetResult(hwnd);
            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                if (msg.Id == Close) break;
                if (msg.Window == _first || msg.Window == _second)
                {
                    bool test = GetMessageExtraInfo() == InputInjector.InjectedExtraInfo;
                    if (msg.Id is KeyDown or KeyUp or LeftDown or LeftUp && !test) continue;
                    if (msg.Id == KeyDown) TranslateMessage(in msg);
                    DispatchMessageW(in msg);
                    if (msg.Id == LeftUp && test && GetFocus() == msg.Window)
                        Volatile.Write(ref _clicked, msg.Window);
                    continue;
                }
                // Only observe our own injected test events. Never retain the
                // user's keystrokes, pointer trajectory or clipboard contents.
                if (msg.Window == hwnd && msg.Id is >= KeyDown and <= Char or >= Move and <= Wheel)
                {
                    if (msg.Id >= Move) Interlocked.Increment(ref _pointerMessages);
                    if (GetMessageExtraInfo() == InputInjector.InjectedExtraInfo)
                    {
                        if (msg.Id == LeftDown)
                        {
                            SetFocus(hwnd);
                            Volatile.Write(ref _clicked, 0);
                        }
                        _observed.Enqueue(msg);
                        if (msg.Id == KeyDown && msg.W == Seven) TranslateMessage(in msg);
                    }
                    else if (msg.Id == Char && msg.W == Seven) _observed.Enqueue(msg);
                    continue;
                }
                DispatchMessageW(in msg);
            }
        }
        catch (Exception ex) when (_ready.TrySetException(ex)) { }
        finally { DestroyWindow(hwnd); }
    }

    private bool OwnsArea() => WindowFromPoint(_start) == _window &&
        WindowFromPoint(_end) == _window && WindowFromPoint(new(_end.X + 30, _end.Y + 30)) == _window;
    private bool IsTarget() => GetForegroundWindow() == _window && OwnsArea();

    private void Guard()
    {
        if (!IsTarget()) throw new InvalidOperationException("Test window is not the input target. No further input sent.");
    }

    private static nint Pack(Point p) => p.X | (p.Y << 16);

    private static Point Field(nint control)
    {
        if (!GetWindowRect(control, out var rect)) throw new Win32Exception();
        Point point = new(rect.Left + 158, (rect.Top + rect.Bottom) / 2);
        if (WindowFromPoint(point) != control) throw new InvalidOperationException("Test input field is obscured.");
        return point;
    }

    private static bool ContainsText(nint control, string expected)
    {
        var text = new StringBuilder(64);
        return GetWindowTextW(control, text, text.Capacity) == expected.Length &&
            text.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    // Look only at the blank/ink contrast in our own two edit boxes on the
    // received stream. No desktop image or user keystroke is recorded.
    private bool TextVisible(ScreenFrame frame, nint control)
    {
        if (!GetWindowRect(control, out var rect)) return false;
        int X(int v) => v * frame.Width / _bounds.Width;
        int Y(int v) => v * frame.Height / _bounds.Height;
        var pixels = frame.Pixels;
        int luminance = pixels[4 * (Y(rect.Top + 12) * frame.Width + X(rect.Left + 120)) + 1];
        int ink = 0;
        for (int y = Y(rect.Top + 5); y < Y(rect.Bottom - 5); y++)
        for (int x = X(rect.Left + 9); x < X(rect.Left + 54); x++)
            if (Math.Abs(pixels[4 * (y * frame.Width + x) + 1] - luminance) > 60) ink++;
        return ink >= 3;
    }

    private static bool Near(Point a, Point b) => Math.Abs(a.X - b.X) <= 1 && Math.Abs(a.Y - b.Y) <= 1;
    private int Count(uint message, int code = -1) =>
        _observed.Count(m => m.Id == message && (code < 0 || (int)m.W == code));

    internal static async Task RunAsync(Process app, nint main, DeviceSession peer, ChatConnection channel,
        AppSettings settings, SourceDesktop source, CancellationToken ct)
    {
        if (!GetCursorPos(out var initial) || new[] { 1, 2, 4, 16, 17, 18, 91, 92, Seven, Right, F15 }.Any(IsDown))
            throw new InvalidOperationException("Input test needs an idle pointer and no held keys.");
        var check = new NativeInputChecks();
        var window = Task.Factory.StartNew(check.RunWindow, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        check._window = await check._ready.Task.WaitAsync(ct);
        try
        {
            await NativeChecks.WaitAsync(check.IsTarget, "own foreground input window", ct);
            await check.ExerciseAsync(app, main, peer, channel, settings, source, ct);
        }
        catch
        {
            string Hit(Point point)
            {
                var hit = WindowFromPoint(point);
                return hit == check._window ? "test" : hit == check._first ? "first" :
                    hit == check._second ? "second" : hit == main ? "main" : hit == 0 ? "none" : "outside";
            }
            Console.WriteLine($"Test region hit={Hit(check._start)}/{Hit(check._end)}/{Hit(new(check._end.X + 30, check._end.Y + 30))}");
            bool placed = GetCursorPos(out var current) && Near(current, check._start);
            bool centered = Near(current, new(check._bounds.Width / 2, check._bounds.Height / 2));
            Console.WriteLine($"Test window foreground={GetForegroundWindow()==check._window} hit={check.IsTarget()} centered={centered} atStart={placed} pointerCount={check._pointerMessages} tagged={check._observed.Count} held={IsDown(1)} allowed={peer.CanControlScreen} connected={channel.IsConnected}");
            throw;
        }
        finally
        {
            // A regression could leave a test button down. Only undo presses
            // seen by this window, and never move an unrelated user's pointer.
            if (check.Count(LeftDown) > check.Count(LeftUp) && IsDown(1))
                InputInjector.Inject(new() { Kind = InputEventKind.MouseUp, Arg1 = 1 });
            if (check.Count(KeyDown, F15) > check.Count(KeyUp, F15) && IsDown(F15))
                InputInjector.Inject(new() { Kind = InputEventKind.KeyUp, Arg1 = F15 });
            if (GetCursorPos(out var p))
            {
                nint hit = WindowFromPoint(p);
                if (hit == check._window || hit == check._first || hit == check._second ||
                    (GetForegroundWindow() == check._window && p.X is >= 0 and <= 4))
                    SetCursorPos(initial.X, initial.Y);
            }
            PostMessageW(check._window, Close, 0, 0);
            await window.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private async Task ExerciseAsync(Process app, nint main, DeviceSession peer, ChatConnection channel,
        AppSettings settings, SourceDesktop source, CancellationToken ct)
    {
        Task Wait(Func<bool> condition, string label) => NativeChecks.WaitAsync(() =>
        {
            peer.DrainUiActions();
            return condition();
        }, label, ct);
        var input = new ScreenInput(() => peer.CanControlScreen, peer.SendScreenInput, () => { });
        Duxel.Core.UiRect canvas = new(0, 0, _bounds.Width, _bounds.Height);
        input.Arrange(0, canvas, canvas);
        void Send(uint id, int code, Point point = default)
        {
            Guard();
            if (!input.Handle(id, unchecked((nuint)code), Pack(point)))
                throw new InvalidDataException($"Viewer rejected test event {id:X}");
        }
        peer.SetInputSharingEnabled(true);
        if (input.Handle(LeftDown, 0, Pack(_start))) throw new InvalidOperationException("Single grant");
        await NativeChecks.ClickAsync(app, main, 146, 360, ct);
        await Wait(() => peer.CanControlScreen, "both devices allow control");
        Guard();
        InputInjector.Inject(new() { Kind = InputEventKind.ScreenMove, Arg1 = 33024, Arg2 = 32896 });
        await Wait(() => Count(Move) != 0, "target window sees the tagged center move");
        Console.WriteLine("PASS test window observed a tagged local cursor move");
        Send(LeftDown, 1, _start);
        await Wait(() => Count(LeftDown) == 1, "Windows left down");
        Send(Move, 1, _end);
        await Wait(() => _observed.Any(m => m.Id == Move && (m.W & 1) != 0 && Near(m.Point, _end)), "Windows drag");
        Send(LeftUp, 0, _end);
        Send(RightDown, 2, _end);
        Send(RightUp, 0, _end);
        Send(Wheel, 120 << 16, _end);
        await Wait(() => Count(LeftUp) == 1 && Count(RightDown) == 1 && Count(RightUp) == 1 &&
            _observed.Any(m => m.Id == Wheel && (short)(m.W >> 16) == 120), "Windows buttons and wheel");
        if (!Near(_observed.First(m => m.Id == LeftDown).Point, _start) ||
            !Near(_observed.First(m => m.Id == LeftUp).Point, _end)) throw new InvalidDataException("Windows positions");
        Console.WriteLine("PASS Native AOT QUIC to Windows left/right click, drag, wheel and pointer coordinates within one pixel");
        Send(KeyDown, Seven);
        Send(KeyUp, Seven);
        Send(KeyDown, Right);
        Send(KeyUp, Right);
        await Wait(() => Count(KeyDown, Seven) == 1 && Count(KeyUp, Seven) == 1 &&
            Count(Char, Seven) == 1 && Count(KeyUp, Right) == 1, "Windows character and key events");
        bool extended = _observed.Any(m => m.Id == KeyDown && m.W == Right && (m.L & (1 << 24)) != 0);
        Console.WriteLine($"PASS Native AOT QUIC to Windows character, key down/up and navigation key, extended={extended}");
        var frame = peer.Screen!.State.Remote!;
        Duxel.Core.UiRect viewer = new(0, 0, 1040, 660);
        var picture = ScreenInput.Fit(new(0, ScreenPanel.ToolbarHeight, viewer.Width,
            viewer.Height - ScreenPanel.ToolbarHeight), frame.Width, frame.Height);
        input.Arrange(0, viewer, picture);
        async Task TypeInViewer(nint field, string text)
        {
            Point p = Field(field);
            Point hit = new((int)Math.Round(picture.X + (picture.Width - 1) * p.X / (_bounds.Width - 1)),
                (int)Math.Round(picture.Y + (picture.Height - 1) * p.Y / (_bounds.Height - 1)));
            Volatile.Write(ref _clicked, 0);
            Send(LeftDown, 1, hit);
            Send(LeftUp, 0, hit);
            await Wait(() => Volatile.Read(ref _clicked) == field, "scaled viewer click focuses the selected edit");
            foreach (char key in text)
            {
                if (Volatile.Read(ref _clicked) != field) throw new InvalidOperationException("Target lost focus.");
                Send(KeyDown, key);
                Send(KeyUp, key);
            }
            await Wait(() => ContainsText(field, text), "exact characters in clicked Windows edit");
            await Wait(() => peer.Screen.State.Remote is { } current && TextVisible(current, field),
                "rendered characters return in the stream");
        }
        await TypeInViewer(_first, "SHARE 11");
        if (!ContainsText(_second, "")) throw new InvalidDataException("Untargeted field changed");
        await TypeInViewer(_second, "DESK 22");
        if (!ContainsText(_first, "SHARE 11")) throw new InvalidDataException("First field changed");
        Console.WriteLine($"PASS 1040x660 viewer, {frame.Width}x{frame.Height} stream, two Windows EDIT targets and text visible in returned frames");
        input.Arrange(0, canvas, canvas);
        Send(LeftDown, 1, _start);
        Send(KeyDown, F15);
        await Wait(() => Count(KeyDown, F15) == 1 && Count(LeftDown) == 2, "hold before Escape");
        Send(KeyDown, Escape);
        await Wait(() => Count(KeyUp, F15) == 1 && Count(LeftUp) == 2, "Windows release on Escape");
        if (IsDown(F15) || IsDown(1) || input.Active || Count(KeyDown, Escape) != 0)
            throw new InvalidDataException("Escape must stay local and release all inputs");
        Console.WriteLine("PASS Escape releases held Windows test key and drag without forwarding Escape");
        peer.Screen!.EndViewing();
        await Wait(() => peer.Screen.State.Remote == null && !peer.IsInputSharingEnabled && !peer.PeerInputEnabled,
            "end sharing disarms input");

        // The simulated sender has no local edge hooks. The signed receiver must
        // opt into edge mode separately. Only small moves inside the target are allowed.
        Task Grant(bool enabled) => channel.SendSharePreferencesAsync(new() { InputSharingEnabled = enabled },
            settings.Nickname, settings.DeviceId, settings.TransferPort, ct);
        await Grant(true);
        await NativeChecks.ClickAsync(app, main, 146, 360, ct);
        await Wait(() => peer.PeerInputEnabled, "separate edge consent");
        Guard();
        if (!GetCursorPos(out var before) || !Near(before, _start)) throw new InvalidOperationException("Pointer moved outside test");
        await channel.SendInputEventsAsync([
            new() { Kind = InputEventKind.MouseMove, Arg1 = 13, Arg2 = 9 },
            new() { Kind = InputEventKind.MouseMove, Arg1 = 16, Arg2 = 14 },
            new() { Kind = InputEventKind.MouseDown, Arg1 = 1 },
            new() { Kind = InputEventKind.KeyDown, Arg1 = F15 }
        ], settings.Nickname, settings.DeviceId, settings.TransferPort, ct);
        await Wait(() => Count(KeyDown, F15) == 2 && Count(LeftDown) == 3, "Windows edge input");
        await Grant(false);
        bool accumulated = Near(_observed.Last(m => m.Id == LeftDown).Point, new(before.X + 29, before.Y + 23));
        Console.WriteLine($"Windows edge input accumulated both deltas={accumulated}");
        await Wait(() => Count(KeyUp, F15) == 2 && Count(LeftUp) == 3, "Windows edge release on revoked permission");
        if (!extended || !accumulated || IsDown(F15) || IsDown(1)) throw new InvalidDataException("Windows input mismatch");
        Console.WriteLine("PASS edge control moves, key and drag released by revoking permission in the signed receiver");
        await Wait(() => NativeChecks.IsWindowVisible(main) && !NativeWindowHook.IsMinimized(main), "restore main after edge release");
        await Task.Delay(300, ct);

        Guard();
        peer.SetInputSharingEnabled(true);
        await Wait(() => peer.IsInputSharingEnabled && peer.PeerInputEnabled && source.Handlers != null,
            "real sender and receiver enable edge mode");
        var sender = source.Handlers!;
        var exit = new MonitorBoundary(source.Monitor, BoundarySide.Right);
        var joined = new MonitorBoundary(_bounds, BoundarySide.Left);
        sender.Move(-1, 0);
        if (source.Captured || sender.BlockLocal()) throw new InvalidOperationException("Inward move crossed the edge");
        ushort startAt = exit.Position(-1, -540);
        sender.Move(1, 0);
        await Wait(() => source.Captured && sender.BlockLocal() &&
            GetCursorPos(out var p) && Near(p, joined.Landing(startAt)), "cursor appears at the joined edge");
        async Task Append(nint field, string suffix, string expected)
        {
            Guard();
            if (peer.Screen.State.Remote != null || peer.Screen.State.Sharing || !sender.BlockLocal())
                throw new InvalidOperationException("Edge test must have no screen stream");
            var target = Field(field);
            if (!GetCursorPos(out var position)) throw new Win32Exception();
            sender.Move(target.X - position.X, target.Y - position.Y);
            await Wait(() => GetCursorPos(out var now) && Near(now, target) && WindowFromPoint(now) == field, "edge reaches own field");
            Guard();
            Volatile.Write(ref _clicked, 0);
            sender.Button(1, true);
            sender.Button(1, false);
            await Wait(() => Volatile.Read(ref _clicked) == field, "edge click gives focus");
            foreach (char key in suffix)
            {
                Guard();
                if (Volatile.Read(ref _clicked) != field) throw new InvalidOperationException("Target lost focus.");
                sender.Key(key, true);
                sender.Key(key, false);
            }
            await Wait(() => ContainsText(field, expected), "text appended in the selected edit via edge mode");
        }
        await Append(_second, " PC", "DESK 22 PC");
        if (!ContainsText(_first, "SHARE 11")) throw new InvalidDataException("Wrong edge field");
        await Append(_first, " OK", "SHARE 11 OK");
        if (!ContainsText(_second, "DESK 22 PC")) throw new InvalidDataException("Wrong edge field");
        Console.WriteLine("PASS no video: sender crossed right, receiver entered left at matching height and typed in two separate Windows EDIT fields");
        var point = Field(_first);
        Guard();
        sender.Move(-point.X - 1, 0);
        await Wait(() => !source.Captured && !sender.BlockLocal() && source.Position == exit.Landing(joined.Position(0, point.Y)),
            "source cursor restored at correct offset");
        await Wait(() => NativeChecks.IsWindowVisible(main) && !NativeWindowHook.IsMinimized(main), "restore after crossing back");
        Guard();
        Console.WriteLine("PASS no video: opposite boundary returns control and matching height to the sender without stealing focus");
        sender.Key(0x11, true);
        sender.Key(Escape, true);
        await Wait(() => !peer.IsInputSharingEnabled && source.Handlers == null, "Ctrl+Esc disarms edge input");
        Console.WriteLine("PASS Ctrl+Esc releases sender hooks");
        await NativeChecks.ClickAsync(app, main, 146, 360, ct);
        await Wait(() => !peer.PeerInputEnabled, "native edge input off");
        Console.WriteLine("PASS original main window restored after edge control and input checkbox disabled");
    }

    private static bool IsDown(int key) => GetAsyncKeyState(key) < 0;
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal nint Window;
        internal uint Id;
        internal nuint W;
        internal nint L;
        internal uint Time;
        internal Point Point;
        internal uint Reserved;
    }
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowExW(uint ex, string type, string title, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern int GetMessageW(out Message msg, nint hwnd, uint first, uint last);
    [DllImport("user32")] private static extern nint DispatchMessageW(in Message msg);
    [DllImport("user32")] private static extern bool TranslateMessage(in Message msg);
    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32")] private static extern nint GetMessageExtraInfo();
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern nint GetFocus();
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);
    [DllImport("user32")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
}
