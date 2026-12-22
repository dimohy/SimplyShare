using System.ComponentModel;
using System.Runtime.InteropServices;
using SimplyShare.Core.Input;
using SimplyShare.Core;

namespace SimplyShare.AppHost;

internal sealed class NativeWindowHook : IDisposable
{
    private const uint WmDropFiles = 0x0233;
    private const int SwShowNa = 8;
    private static readonly SubclassProcedure Procedure = WindowProcedure;
    private static long _nextSubclassId;

    private readonly nint _windowHandle;
    private readonly nuint _subclassId;
    private readonly Action<IReadOnlyList<string>>? _filesDropped;
    private readonly Func<uint, nuint, nint, bool>? _input;
    private GCHandle _selfHandle;
    private int _disposed;

    public NativeWindowHook(
        nint windowHandle,
        Action<IReadOnlyList<string>>? filesDropped = null,
        Func<uint, nuint, nint, bool>? input = null)
    {
        _windowHandle = windowHandle;
        _filesDropped = filesDropped;
        _input = input;
        _subclassId = unchecked((nuint)Interlocked.Increment(ref _nextSubclassId));
        _selfHandle = GCHandle.Alloc(this);

        if (!SetWindowSubclass(windowHandle, Procedure, _subclassId, GCHandle.ToIntPtr(_selfHandle)))
        {
            _selfHandle.Free();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "창 메시지 훅을 설치하지 못했습니다.");
        }

        if (_filesDropped != null) DragAcceptFiles(windowHandle, true);
    }

    public static bool IsMinimized(nint windowHandle)
        => windowHandle != nint.Zero && IsIconic(windowHandle);

    internal static bool CanHide(nint windowHandle)
        => windowHandle != 0 && IsWindowVisible(windowHandle) && !IsIconic(windowHandle);

    // Minimizing the main window also triggers the tray's WM_SIZE handler.
    // Hiding it directly preserves a usable client area for queued UI updates.
    internal static bool HideIfVisible(nint windowHandle)
        => CanHide(windowHandle) && ShowWindow(windowHandle, 0);

    // Returning control must leave focus in the document the user was editing.
    internal static void ShowWithoutActivation(nint windowHandle)
    {
        if (windowHandle != 0 && !IsWindowVisible(windowHandle))
            _ = ShowWindow(windowHandle, SwShowNa);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_filesDropped != null) DragAcceptFiles(_windowHandle, false);
        _ = RemoveWindowSubclass(_windowHandle, Procedure, _subclassId);
        if (_selfHandle.IsAllocated)
        {
            _selfHandle.Free();
        }
    }

    private static nint WindowProcedure(
        nint windowHandle,
        uint message,
        nuint wParam,
        nint lParam,
        nuint subclassId,
        nint referenceData)
    {
        _ = subclassId;

        if (referenceData != nint.Zero && GCHandle.FromIntPtr(referenceData).Target is NativeWindowHook hook)
        {
            if (message == WmDropFiles)
            {
                hook.HandleDroppedFiles((nint)wParam);
                return nint.Zero;
            }

            // Injected events must not cascade to another peer or grant sharing rights.
            if (message is >= 0x100 and <= 0x109 or >= 0x200 and <= 0x20E &&
                GetMessageExtraInfo() == InputInjector.InjectedExtraInfo) return 0;
            if (hook._input?.Invoke(message, wParam, lParam) == true) return 0;
        }

        return DefSubclassProc(windowHandle, message, wParam, lParam);
    }

    private unsafe void HandleDroppedFiles(nint dropHandle)
    {
        try
        {
            var fileCount = DragQueryFileW(dropHandle, uint.MaxValue, null, 0);
            var paths = new List<string>((int)fileCount);

            for (uint index = 0; index < fileCount; index++)
            {
                var characterCount = DragQueryFileW(dropHandle, index, null, 0);
                var buffer = new char[characterCount + 1];
                fixed (char* path = buffer)
                {
                    if (characterCount > 0 && DragQueryFileW(dropHandle, index, path, characterCount + 1) == characterCount)
                        paths.Add(new string(path, 0, (int)characterCount));
                }
            }

            if (paths.Count > 0)
            {
                _filesDropped?.Invoke(paths);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(NativeWindowHook), $"드롭 파일 처리 실패: {ex}");
        }
        finally
        {
            DragFinish(dropHandle);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProcedure(
        nint windowHandle,
        uint message,
        nuint wParam,
        nint lParam,
        nuint subclassId,
        nint referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        nint windowHandle,
        SubclassProcedure procedure,
        nuint subclassId,
        nint referenceData);

    [DllImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        nint windowHandle,
        SubclassProcedure procedure,
        nuint subclassId);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint windowHandle, uint message, nuint wParam, nint lParam);

    [DllImport("shell32.dll")]
    private static extern void DragAcceptFiles(nint windowHandle, [MarshalAs(UnmanagedType.Bool)] bool accept);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe uint DragQueryFileW(nint dropHandle, uint fileIndex, char* fileName, uint characterCount);

    [DllImport("shell32.dll")]
    private static extern void DragFinish(nint dropHandle);

    [DllImport("user32.dll")]
    private static extern nint GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint windowHandle, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint windowHandle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint windowHandle);
}
