using System.Diagnostics;
using SimplyShare.Core;

namespace SimplyShare.AppHost;

internal sealed class FrameClock(int fps) : IDisposable
{
    private readonly HighResolutionTimer _timer = new();
    private readonly long _period = Stopwatch.Frequency / fps;
    private long _next;

    internal void Wait(CancellationToken token)
    {
        var now = Stopwatch.GetTimestamp();
        if (_next == 0 || now - _next > _period) _next = now;
        var remaining = _next - now;
        _next += _period;
        if (remaining > 0) _timer.Wait(remaining * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        token.ThrowIfCancellationRequested();
    }

    public void Dispose() => _timer.Dispose();
}
