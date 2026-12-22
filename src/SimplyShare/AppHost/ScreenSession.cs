using System.Buffers;
using System.Runtime.InteropServices;
using SimplyShare.Core;
using SimplyShare.Core.Transfer;

namespace SimplyShare.AppHost;

// Lifetime and consent belong to the current connection, never to a saved device.
internal sealed class ScreenSession : IDisposable
{
    internal const int TargetFps = 60;
    private readonly ChatConnection _connection;
    private readonly Action _refresh;
    private readonly Action _present;
    private readonly Func<ScreenFrame>? _capture;
    private readonly Func<ScreenPointer?>? _pointer;
    private readonly object _gate = new();
    private CancellationTokenSource? _sharing;
    private bool _closed;
    private volatile bool _patches, _video;
    private const int CaptureHeadroom = 4; // Allow for UI coalescing on displays faster than 60 Hz.
    internal long SentVideoCount => _connection.VideoCount;
    private ScreenFrame? _canvas, _pending;
    private bool _merge;
    private ScreenState _state = new();

    internal long SentBytes => _connection.ScreenBytes;
    internal ScreenState State { get { lock (_gate) return _state; } }

    internal ScreenSession(ChatConnection connection, Action refresh, Func<ScreenFrame>? capture = null, Action? present = null,
        Func<ScreenPointer?>? pointer = null)
    {
        _connection = connection;
        _capture = capture;
        _pointer = pointer ?? (capture == null ? Core.Input.NativeCursor.OnPrimary : null);
        _refresh = refresh;
        _present = present ?? refresh;
        connection.ScreenReceived += Receive;
        connection.PointerReceived += ReceivePointer;
        connection.Disconnected += Dispose;
        _ = SignalAsync(ScreenSignal.Available);
        _ = SignalAsync(ScreenSignal.SupportsPatches);
        _ = SignalAsync(ScreenSignal.SupportsVideo);
        _ = SignalAsync(ScreenSignal.SupportsControl);
        _ = SignalAsync(ScreenSignal.SupportsViewer);
    }

    private void ReceivePointer(ScreenPointer? position)
    {
        lock (_gate)
        {
            if (_closed || !_state.ViewerSupported || _state.Remote == null || _state.Pointer == position) return;
            _state = _state with { Pointer = position };
        }
        _present();
    }

    internal void EndViewing()
    {
        lock (_gate)
            if (_closed || !_state.ViewerSupported || _state.Remote == null) return;
        _ = SignalAsync(ScreenSignal.EndViewing);
    }

    private void Receive(ScreenSignal signal, ScreenFrame? frame)
    {
        bool videoFrame;
        lock (_gate)
        {
            if (_closed) return;
            videoFrame = frame != null && _state.Remote != null;
            if (signal is ScreenSignal.SupportsVideo or ScreenSignal.VideoDisabled)
            {
                _video = signal == ScreenSignal.SupportsVideo;
                return;
            }
            if (signal == ScreenSignal.EndViewing && _state.ViewerSupported) _sharing?.Cancel();
            if (signal == ScreenSignal.SupportsPatches) { _patches = true; return; }
            if (signal == ScreenSignal.Patch && frame != null)
            {
                if (_state.Remote == null) throw new InvalidDataException("전체 화면을 먼저 받아야 합니다.");
                _canvas ??= _state.Remote with { Pixels = (byte[])_state.Remote.Pixels.Clone() };
                frame.ApplyTo(_canvas);
                _merge |= _pending != null;
                _pending = frame;
                frame = _canvas with { };
            }
            else if (signal is ScreenSignal.Frame or ScreenSignal.Stop)
            {
                _canvas = null;
                _pending = frame;
                _merge = false;
            }
            _state = signal switch
            {
                ScreenSignal.EndViewing when _sharing != null && _state.ViewerSupported => _state with { Stopping = true },
                ScreenSignal.SupportsViewer => _state with { ViewerSupported = true },
                ScreenSignal.SupportsControl => _state with { ControlSupported = true },
                ScreenSignal.Available => _state with { Supported = true },
                ScreenSignal.Request when _sharing is null => _state with { Requested = true },
                ScreenSignal.Cancel => _state with { Requested = false },
                ScreenSignal.Decline when _state.Waiting => _state with { Waiting = false, Notice = "요청 거절됨" },
                ScreenSignal.Frame or ScreenSignal.Patch => _state with { Remote = frame, Waiting = false, Notice = "" },
                ScreenSignal.Stop => _state with { Remote = null, Pointer = null, Waiting = false, Notice = "화면 보기를 종료했습니다." },
                _ => _state
            };
        }
        if (videoFrame) _present();
        else _refresh();
    }

    // Preserve a complete image if several patches arrived between UI frames.
    internal ScreenState TakeView(out ScreenUpload? upload, bool full = false)
    {
        lock (_gate)
        {
            var pixels = full || _merge ? _state.Remote : _pending;
            upload = pixels == null ? null : new ScreenUpload(pixels);
            _pending = null;
            _merge = false;
            return _state;
        }
    }

    internal void ToggleRequest()
    {
        lock (_gate)
        {
            if (_closed || !_state.Supported || _state.Remote != null) return;
            _state = _state with { Waiting = !_state.Waiting, Notice = "" };
            _ = SignalAsync(_state.Waiting ? ScreenSignal.Request : ScreenSignal.Cancel);
        }
        _refresh();
    }

    internal void Decline()
    {
        lock (_gate)
        {
            if (_closed || !_state.Requested) return;
            _state = _state with { Requested = false };
            _ = SignalAsync(ScreenSignal.Decline);
        }
        _refresh();
    }

    internal void Start(bool acceptingRequest)
    {
        lock (_gate)
        {
            if (_closed || !_state.Supported || _sharing != null || (acceptingRequest && !_state.Requested)) return;
            _state = _state with { Requested = false, Sharing = true, Notice = "" };
            var source = _sharing = new CancellationTokenSource();
            _ = Task.Run(() => StreamAsync(source.Token));
        }
        _refresh();
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _sharing?.Cancel();
            _state = _state with { Stopping = _sharing != null };
        }
        _refresh();
    }

    private async Task StreamAsync(CancellationToken cancellationToken)
    {
        var failed = false;
        using var video = new MotionEncoder();
        try
        {
            using var desktop = _capture == null ? OpenDesktop() : null;
            using var clock = new FrameClock(TargetFps + CaptureHeadroom);
            ScreenFrame? last = null;
            ScreenPointer? previousPointer = null;
            byte[]? spare = null, delta = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                clock.Wait(cancellationToken);
                if (last != null && _pointer != null && State.ViewerSupported)
                {
                    var position = _pointer();
                    if (position != previousPointer)
                    {
                        await _connection.SendPointerAsync(position, cancellationToken);
                        previousPointer = position;
                    }
                }
                var frame = _capture != null ? _capture() :
                    desktop != null ? desktop.Next(spare) : DesktopCapture.Capture();
                var videoPacket = frame == null ? null : video.TryCompress(frame, last, _video, cancellationToken);
                if (videoPacket != null)
                {
                    await _connection.SendVideoAsync(frame!.Width, frame.Height, videoPacket, cancellationToken);
                }
                else
                {
                    // Restore exact RGB pixels after video before restarting differential updates.
                    var patches = _patches && !video.NeedsKeyFrame;
                    if (frame != null && patches && (delta == null || delta.Length < frame.Length))
                        delta = new byte[frame.Length];
                    var update = frame?.ChangesFrom(last, patches, delta);
                    if (update == null)
                    {
                        if (last != null && video.ShouldRefresh(_video))
                        {
                            await _connection.SendScreenAsync(ScreenSignal.Frame, last, cancellationToken);
                            video.Refreshed();
                        }
                        continue;
                    }
                    video.Refreshed();
                    await _connection.SendScreenAsync(update.IsPatch ? ScreenSignal.Patch : ScreenSignal.Frame, update, cancellationToken);
                }
                spare = last?.Pixels;
                last = frame;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            failed = true;
            AppLogger.Log(nameof(ScreenSession), $"화면 공유 실패: {ex.Message}");
        }
        finally
        {
            await SignalAsync(ScreenSignal.Stop);
            lock (_gate)
            {
                _sharing?.Dispose();
                _sharing = null;
                if (!_closed)
                    _state = _state with { Sharing = false, Stopping = false, Notice = failed ? "화면 공유 실패" : "" };
            }
            _refresh();
        }
    }

    private static DesktopDuplication? OpenDesktop()
    {
        try { return new DesktopDuplication(); }
        catch (Exception ex) when (ex is COMException or NotSupportedException)
        {
            AppLogger.Log(nameof(ScreenSession), $"DXGI 초기화 실패, GDI 호환 캡처 사용: {ex.Message}");
            return null;
        }
    }

    private async Task SignalAsync(ScreenSignal signal)
    {
        try
        {
            if (_connection.IsConnected)
                await _connection.SendScreenAsync(signal, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(ScreenSession), $"화면 공유 알림 실패: {ex.Message}");
            Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _sharing?.Cancel();
            _canvas = _pending = null;
            _state = new();
            _connection.ScreenReceived -= Receive;
            _connection.PointerReceived -= ReceivePointer;
            _connection.Disconnected -= Dispose;
        }
    }
}

// The renderer may consume the pixels after the next network frame arrives.
internal sealed class ScreenUpload : IMemoryOwner<byte>
{
    private byte[]? _data;
    internal readonly int X, Y, Width, Height;
    public Memory<byte> Memory => _data.AsMemory(0, Width * Height * 4);

    internal ScreenUpload(ScreenFrame frame)
    {
        X = Math.Max(0, frame.X);
        Y = Math.Max(0, frame.Y);
        Width = frame.Width;
        Height = frame.Height;
        _data = ArrayPool<byte>.Shared.Rent(frame.Length);
        frame.Pixels.AsSpan(0, frame.Length).CopyTo(_data);
    }

    public void Dispose()
    {
        var pixels = Interlocked.Exchange(ref _data, null);
        if (pixels == null) return;
        pixels.AsSpan(0, Width * Height * 4).Clear();
        ArrayPool<byte>.Shared.Return(pixels);
    }
}

internal sealed record ScreenState(bool Supported = false, bool ControlSupported = false, bool Sharing = false, bool Stopping = false,
    bool Waiting = false, bool Requested = false, ScreenFrame? Remote = null, string Notice = "",
    bool ViewerSupported = false, ScreenPointer? Pointer = null);
