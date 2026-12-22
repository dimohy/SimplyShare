using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimplyShare.Core;

// One auto-reset timer per consumer. No process-wide timer changes or spinning.
internal sealed partial class HighResolutionTimer : IDisposable
{
    private const uint HighResolution = 2, TimerModifyAndSynchronize = 0x100002;
    private readonly SafeWaitHandle _timer;

    internal HighResolutionTimer()
    {
        _timer = CreateWaitableTimerExW(0, 0, HighResolution, TimerModifyAndSynchronize);
        if (_timer.IsInvalid) throw new Win32Exception();
    }

    internal void Wait(long timeSpanTicks)
    {
        long due = -Math.Max(1, timeSpanTicks);
        if (SetWaitableTimerEx(_timer, ref due, 0, 0, 0, 0, 0) == 0) throw new Win32Exception();
        const uint waitTimeout = 258;
        var result = WaitForSingleObject(_timer, 1000);
        if (result == waitTimeout) throw new TimeoutException("화면 처리 타이머가 응답하지 않습니다.");
        if (result != 0) throw new Win32Exception();
    }

    public void Dispose() => _timer.Dispose();

    [LibraryImport("kernel32", SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerExW(nint security, nint name, uint flags, uint access);
    [LibraryImport("kernel32", SetLastError = true)]
    private static partial int SetWaitableTimerEx(SafeWaitHandle timer, ref long due, int period, nint callback, nint arg, nint context, uint tolerance);
    [LibraryImport("kernel32", SetLastError = true)]
    private static partial uint WaitForSingleObject(SafeWaitHandle timer, uint timeout);
}
