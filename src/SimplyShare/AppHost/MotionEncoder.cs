using SimplyShare.Core;
using SimplyShare.Core.Transfer;

namespace SimplyShare.AppHost;

// Keep text and small edits lossless. Switch only for sustained large changes.
internal sealed class MotionEncoder : IDisposable
{
    private const int StartAfter = 3, RefreshAfterMs = 160;
    private const int StartChangePercent = 5, ContinueChangePercent = 1;
    private MediaTransform? _encoder;
    private Task<MediaTransform>? _starting;
    private byte[]? _nv12;
    private long _lastVideo;
    private int _motion;
    private bool _disabled;

    internal bool NeedsKeyFrame => _lastVideo != 0;
    internal bool ShouldRefresh(bool enabled)
        => NeedsKeyFrame && (!enabled || Environment.TickCount64 - _lastVideo >= RefreshAfterMs);
    internal void Refreshed() => _lastVideo = 0;

    internal byte[]? TryCompress(ScreenFrame frame, ScreenFrame? previous,
        bool enabled, CancellationToken token)
    {
        if (!enabled || _disabled || previous == null || ((frame.Width | frame.Height) & 1) != 0 ||
            previous.Width != frame.Width || previous.Height != frame.Height ||
            !LargeChange(frame, previous, NeedsKeyFrame ? ContinueChangePercent : StartChangePercent))
        {
            _motion = 0;
            return null;
        }
        if (++_motion < StartAfter) return null;
        try
        {
            if (_encoder == null)
            {
                int width = frame.Width, height = frame.Height;
                _starting ??= Task.Run(() => new MediaTransform(true, width, height));
                if (!_starting.IsCompleted) return null;
                _encoder = _starting.GetAwaiter().GetResult();
                _starting = null;
                _nv12 = new byte[width * height * 3 / 2];
            }
            if (_encoder.Width != frame.Width || _encoder.Height != frame.Height)
                throw new InvalidDataException("공유 중 해상도가 바뀌었습니다.");
            Nv12Pixels.Encode(frame, _nv12);
            var packet = _encoder.Convert(_nv12!, token);
            if (packet.Length == 0) throw new InvalidDataException("인코더에서 프레임이 지연되었습니다.");
            _lastVideo = Environment.TickCount64;
            return packet;
        }
        catch (Exception ex) when (MediaTransform.Unavailable(ex))
        {
            AppLogger.Log(nameof(MotionEncoder), $"하드웨어 영상 압축 불가, 무손실 전송 유지: {ex.Message}");
            _disabled = true;
            Dispose();
            return null;
        }
    }

    private static bool LargeChange(ScreenFrame frame, ScreenFrame previous, int threshold)
    {
        int changed = 0, sampled = 0;
        for (int y = 8; y < frame.Height; y += 16)
        for (int x = 8; x < frame.Width; x += 16)
        {
            int p = y * frame.Stride + x * 4;
            sampled++;
            if (Math.Abs(frame.Pixels[p+1] - previous.Pixels[p+1]) > 8 ||
                Math.Abs(frame.Pixels[p] - previous.Pixels[p]) > 8 ||
                Math.Abs(frame.Pixels[p+2] - previous.Pixels[p+2]) > 8) changed++;
        }
        return sampled > 0 && changed * 100 >= sampled * threshold;
    }

    public void Dispose()
    {
        _encoder?.Dispose();
        _encoder = null;
        if (_starting is { } starting)
        {
            _ = starting.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully) t.Result.Dispose();
                else if (t.Exception != null) AppLogger.Log(nameof(MotionEncoder), t.Exception.GetBaseException().Message);
            }, TaskScheduler.Default);
            _starting = null;
        }
        if (_nv12 != null) Array.Clear(_nv12);
    }
}
