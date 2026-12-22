using System.Runtime.InteropServices;
using SimplyShare.Models;

namespace SimplyShare.Core.Input;

public static class InputInjector
{
    public static readonly nint InjectedExtraInfo = new(0x53485348); // 'SHSH'
    [ThreadStatic] private static INPUT[]? _singleInputBuffer;
    [ThreadStatic] private static INPUT[]? _batchInputBuffer;
    private static readonly int InputStructSize = Marshal.SizeOf<INPUT>();

    public static void Inject(InputEvent inputEvent)
    {
        try
        {
            POINT? position = null;
            var input = BuildInput(inputEvent, ref position);
            if (input.HasValue)
                Send(input.Value);
        }
        catch (Exception ex)
        {
            AppLogger.Log("InputInjector", $"입력 주입 실패: {ex}");
        }
    }

    public static void InjectBatch(IReadOnlyList<InputEvent> inputEvents)
    {
        if (inputEvents.Count == 0)
            return;

        if (inputEvents.Count == 1)
        {
            Inject(inputEvents[0]);
            return;
        }

        try
        {
            var inputs = _batchInputBuffer;
            if (inputs is null || inputs.Length < inputEvents.Count)
            {
                inputs = new INPUT[inputEvents.Count];
                _batchInputBuffer = inputs;
            }

            var count = 0;
            POINT? position = null;
            for (var i = 0; i < inputEvents.Count; i++)
            {
                var input = BuildInput(inputEvents[i], ref position);
                if (!input.HasValue)
                    continue;

                inputs[count++] = input.Value;
            }

            if (count == 0)
                return;

            var sent = SendInput((uint)count, inputs, InputStructSize);
            if (sent != count)
            {
                AppLogger.Log("InputInjector", $"SendInput 배치 실패 ({sent}/{count}): {Marshal.GetLastWin32Error()}");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("InputInjector", $"배치 입력 주입 실패: {ex}");
        }
    }

    private static INPUT? BuildInput(InputEvent inputEvent, ref POINT? position)
    {
        return inputEvent.Kind switch
        {
            // MOUSEEVENTF_ABSOLUTE without VIRTUALDESK addresses the primary monitor
            // shown in the shared image, even if another monitor is left of it.
            InputEventKind.ScreenMove when (uint)inputEvent.Arg1 <= ushort.MaxValue &&
                (uint)inputEvent.Arg2 <= ushort.MaxValue => new INPUT
                {
                    type = INPUT_MOUSE, U = new InputUnion
                    {
                        mi = new MOUSEINPUT { dx = inputEvent.Arg1, dy = inputEvent.Arg2,
                            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, dwExtraInfo = InjectedExtraInfo }
                    }
                },
            InputEventKind.MouseMove => BuildMouseMoveInput(inputEvent, ref position),
            InputEventKind.MouseDown => BuildMouseButtonInput(inputEvent.Arg1, true),
            InputEventKind.MouseUp => BuildMouseButtonInput(inputEvent.Arg1, false),
            InputEventKind.MouseWheel => BuildMouseWheelInput(inputEvent.Arg1),
            InputEventKind.KeyDown => BuildKeyInput(inputEvent.Arg1, true),
            InputEventKind.KeyUp => BuildKeyInput(inputEvent.Arg1, false),
            _ => null
        };
    }

    private static INPUT? BuildMouseMoveInput(InputEvent move, ref POINT? position)
    {
        int dx = move.Arg1, dy = move.Arg2;
        if (move.DesktopPosition is { } target)
        {
            position = new POINT { X = target.X, Y = target.Y };
            dx = dy = 0;
        }
        else if (dx == 0 && dy == 0)
            return null;

        // SendInput is called after the whole batch is built. GetCursorPos cannot
        // yet reflect a previous move in this batch.
        if (position is not { } pt && !GetCursorPos(out pt))
            return null;

        var bounds = ScreenInfo.VirtualScreen;
        var targetX = (int)Math.Clamp((long)pt.X + dx, bounds.Left, bounds.Right - 1);
        var targetY = (int)Math.Clamp((long)pt.Y + dy, bounds.Top, bounds.Bottom - 1);
        position = new POINT { X = targetX, Y = targetY };

        var width = Math.Max(1, bounds.Width);
        var height = Math.Max(1, bounds.Height);

        // SendInput maps 65536 buckets to the virtual desktop. Aim for the
        // middle of a pixel, including displays to the left of the primary.
        var normX = (int)((targetX - bounds.Left + .5) * 65536 / width);
        var normY = (int)((targetY - bounds.Top + .5) * 65536 / height);

        return new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = normX,
                    dy = normY,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = InjectedExtraInfo
                }
            }
        };
    }

    private static INPUT BuildMouseWheelInput(int delta)
    {
        return new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = MOUSEEVENTF_WHEEL,
                    dwExtraInfo = InjectedExtraInfo
                }
            }
        };
    }

    private static INPUT? BuildMouseButtonInput(int button, bool isDown)
    {
        var flag = button switch
        {
            1 => isDown ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
            2 => isDown ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
            3 => isDown ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
            _ => 0u
        };

        if (flag == 0)
            return null;

        return new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dwFlags = flag,
                    dwExtraInfo = InjectedExtraInfo
                }
            }
        };
    }

    private static INPUT? BuildKeyInput(int virtualKey, bool isDown)
    {
        if (virtualKey is <= 0 or >= 0xFF)
            return null;

        // Navigation keys and right Ctrl/Alt have an E0-prefixed scan code.
        // Without the extended bit some applications interpret them as keypad keys.
        bool extended = virtualKey is >= 0x21 and <= 0x28 or 0x2C or 0x2D or 0x2E or
            0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = (ushort)virtualKey,
                    dwFlags = (isDown ? 0u : KEYEVENTF_KEYUP) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u),
                    dwExtraInfo = InjectedExtraInfo
                }
            }
        };
    }

    private static void Send(INPUT input)
    {
        var inputs = _singleInputBuffer ??= new INPUT[1];
        inputs[0] = input;

        var sent = SendInput(1, inputs, InputStructSize);
        if (sent == 0)
        {
            AppLogger.Log("InputInjector", $"SendInput 실패: {Marshal.GetLastWin32Error()}");
        }
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }
}
