using System.ComponentModel;
using System.Runtime.InteropServices;
using SimplyShare.AppHost;
using SimplyShare.Core.Clipboard;
using SimplyShare.Services;

internal static class WindowsChecks
{
    internal static void Run()
    {
        // Exercise the real Windows listener and UTF-16 memory blocks without
        // reading or replacing the text on the user's clipboard.
        nint window = CreateWindowExW(0, "STATIC", "test", 0, 0, 0, 0, 0, -3, 0, 0, 0);
        if (window == 0) throw new Win32Exception();
        try
        {
            CheckFileDrop(window);
            using var service = new Win32ClipboardService();
            if (!service.Start(window)) throw new Win32Exception();
            service.NotifyChange();
            service.Stop();
            if (service.SetText("blocked")) throw new InvalidOperationException("Stopped service wrote data");
            Console.WriteLine("PASS register and remove native Windows clipboard listener, block writes after stop");
        }
        finally { DestroyWindow(window); }

        const string sample = "첫 줄\r\n다음 줄 🌏";
        var longText = new string('가', IClipboardService.MaxTextLength);
        foreach (string value in new[] { sample, longText, longText + "a" })
        {
            var data = Win32ClipboardService.AllocateUnicode(value);
            if (data == 0) throw new Win32Exception();
            try
            {
                var actual = Win32ClipboardService.ReadUnicode(data);
                if (actual != (value.Length > IClipboardService.MaxTextLength ? null : value))
                    throw new InvalidDataException("Clipboard character limit");
            }
            finally { Win32ClipboardService.GlobalFree(data); }
        }
        Console.WriteLine("PASS Windows movable Unicode buffers, CRLF, emoji, text cap and oversize rejection");
    }

    // Route a DROPFILES block through the same subclass procedure as the main and chat windows.
    private static void CheckFileDrop(nint window)
    {
        const int Header = 20;
        string[] paths = [@"D:\자료\예시 파일.txt", @"D:\사진첩\지난 달"];
        var names = string.Join('\0', paths) + "\0\0";
        IReadOnlyList<string>? received = null;
        using var hook = new NativeWindowHook(window, files => received = files);
        var drop = GlobalAlloc(0x42, (nuint)(Header + names.Length * sizeof(char)));
        if (drop == 0) throw new Win32Exception();
        var pointer = GlobalLock(drop);
        if (pointer == 0)
        {
            Win32ClipboardService.GlobalFree(drop);
            throw new Win32Exception();
        }
        Marshal.WriteInt32(pointer, Header);
        Marshal.WriteInt32(pointer, 16, 1);
        Marshal.Copy(names.ToCharArray(), 0, pointer + Header, names.Length);
        GlobalUnlock(drop);
        // DragFinish in the window procedure takes ownership.
        SendMessageW(window, 0x0233, drop, 0);
        if (received == null || !received.SequenceEqual(paths)) throw new InvalidOperationException("WM_DROPFILES");
        Console.WriteLine("PASS native file and folder drop through window hook, spaces and Korean names preserved");
    }

    [DllImport("kernel32")] static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] static extern nint GlobalLock(nint data);
    [DllImport("kernel32")] static extern bool GlobalUnlock(nint data);
    [DllImport("user32", ExactSpelling = true)] static extern nint SendMessageW(nint window, uint message, nint w, nint l);
    [DllImport("user32",CharSet=CharSet.Unicode,SetLastError=true)] static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] static extern bool DestroyWindow(nint hwnd);
}
