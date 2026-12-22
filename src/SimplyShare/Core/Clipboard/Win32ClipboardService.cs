using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SimplyShare.Services;

namespace SimplyShare.Core.Clipboard;

[SupportedOSPlatform("windows")]
internal sealed partial class Win32ClipboardService : IClipboardService, IDisposable
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const int RetryDelayMs = 15, OpenAttempts = 5;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private volatile nint _owner;
    private uint _lastSequence;

    public event Action<string>? ClipboardTextChanged;

    // No cached clipboard text. In particular, clearing it or copying a file
    // must make a previous text selection unavailable immediately.
    public bool HasText => _owner != 0 && IsClipboardFormatAvailable(CfUnicodeText);
    public string? CurrentText => ReadText(externalOnly: false);

    public bool Start(nint window)
    {
        lock (_gate)
        {
            if (window == 0 || _owner != 0 || _lifetime.IsCancellationRequested) return false;
            _owner = window;
            _lastSequence = GetClipboardSequenceNumber();
            return AddClipboardFormatListener(window);
        }
    }

    public void Stop()
    {
        _lifetime.Cancel();
        lock (_gate)
        {
            if (_owner != 0) RemoveClipboardFormatListener(_owner);
            _owner = 0;
        }
    }

    public void Dispose()
    {
        Stop();
        _lifetime.Dispose();
    }

    public void NotifyChange()
    {
        if (ClipboardTextChanged is not { } subscriber) return;
        var sequence = GetClipboardSequenceNumber();
        // A delayed-rendering owner can take time. Keep clipboard I/O off the UI thread.
        _ = ReadChangeAsync(sequence, subscriber, _lifetime.Token);
    }

    private async Task ReadChangeAsync(uint sequence, Action<string> subscriber, CancellationToken token)
    {
        try
        {
            await Task.Delay(RetryDelayMs, token).ConfigureAwait(false);
            if (sequence != GetClipboardSequenceNumber() || ClipboardTextChanged != subscriber) return;
            var text = ReadText(externalOnly: true, sequence);
            if (!string.IsNullOrEmpty(text) && !token.IsCancellationRequested && ClipboardTextChanged == subscriber)
                subscriber(text);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { AppLogger.Log(nameof(Win32ClipboardService), $"클립보드 읽기 실패: {ex.Message}"); }
    }

    private string? ReadText(bool externalOnly, uint sequence = 0)
    {
        lock (_gate)
        {
            if (_owner == 0 || !HasText || !TryOpenClipboard(0)) return null;
            try
            {
                if (externalOnly && (sequence == _lastSequence || sequence != GetClipboardSequenceNumber() ||
                    GetClipboardOwner() == _owner)) return null;
                var text = ReadUnicode(GetClipboardData(CfUnicodeText));
                if (externalOnly) _lastSequence = GetClipboardSequenceNumber();
                return text;
            }
            finally { CloseClipboard(); }
        }
    }

    public bool SetText(string text)
    {
        if (text.Length is 0 or > IClipboardService.MaxTextLength || text.Contains('\0')) return false;
        lock (_gate)
        {
            if (_owner == 0) return false;
            // Allocate and fill the replacement before touching the existing clipboard.
            nint data = AllocateUnicode(text);
            if (data == 0) return false;
            try
            {
                if (!TryOpenClipboard(_owner)) return false;
                try
                {
                    if (!EmptyClipboard() || SetClipboardData(CfUnicodeText, data) == 0) return false;
                    data = 0; // Ownership has passed to Windows.
                    _lastSequence = GetClipboardSequenceNumber();
                    return true;
                }
                finally { CloseClipboard(); }
            }
            finally { if (data != 0) GlobalFree(data); }
        }
    }

    internal static unsafe nint AllocateUnicode(string text)
    {
        var data = GlobalAlloc(GmemMoveable, checked((nuint)(text.Length + 1) * sizeof(char)));
        if (data == 0) return 0;
        var ptr = GlobalLock(data);
        if (ptr == 0)
        {
            GlobalFree(data);
            return 0;
        }
        try
        {
            var buffer = new Span<char>((void*)ptr, text.Length + 1);
            text.AsSpan().CopyTo(buffer);
            buffer[^1] = '\0';
            return data;
        }
        finally { GlobalUnlock(data); }
    }

    internal static unsafe string? ReadUnicode(nint data)
    {
        if (data == 0) return null;
        var count = (int)Math.Min(GlobalSize(data) / sizeof(char), IClipboardService.MaxTextLength + 1u);
        var ptr = GlobalLock(data);
        if (ptr == 0) return null;
        try
        {
            var buffer = new ReadOnlySpan<char>((void*)ptr, count);
            int end = buffer.IndexOf('\0');
            return end < 0 ? null : new string(buffer[..end]);
        }
        finally { GlobalUnlock(data); }
    }

    private static bool TryOpenClipboard(nint window)
    {
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (OpenClipboard(window)) return true;
            if (attempt + 1 < OpenAttempts) Thread.Sleep(RetryDelayMs);
        }
        return false;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AddClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveClipboardFormatListener(nint window);

    [LibraryImport("user32.dll")]
    private static partial uint GetClipboardSequenceNumber();

    [LibraryImport("user32.dll")]
    private static partial nint GetClipboardOwner();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsClipboardFormatAvailable(uint format);

    [LibraryImport("kernel32.dll")]
    private static partial nuint GlobalSize(nint memory);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr newOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr GetClipboardData(uint uFormat);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalLock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial IntPtr GlobalFree(IntPtr hMem);
}