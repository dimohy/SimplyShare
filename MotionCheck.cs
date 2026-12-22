using System.Diagnostics;
using System.Runtime.InteropServices;
using Duxel.App;
using Duxel.Core;
using Duxel.Windows.App;
using SimplyShare.AppHost;
using SimplyShare.Core.Transfer;

// Local only. A small moving clock is read back from the Duxel framebuffer, never saved.
internal sealed class MotionCheck(DeviceSession? state, int seconds, MotionCheck? reverse = null) : UiScreen
{
    private Process? _observer;
    private Task? _reading;
    internal static void PreviewWindow(nint handle) => SetWindowPos(handle, 0, -10000, -10000, 0, 0, 0x15);
    private const string WindowTitle = "SimplyShare · local motion test";
    private readonly ScreenPanel? _viewer = state == null ? null : new(state);
    private ScreenPanel Panel => _viewer ?? throw new InvalidOperationException();
    private readonly List<(long Time, double Delay)> _displayed = [];
    // In duplex mode both viewers see one physical clock. Each keeps its own
    // pre-encoder/decoder observations, desktop observer and list of display times.
    private readonly long[] _timestamps = reverse?._timestamps ?? new long[1 << Bits];
    private (nint Window, int Owner)? _publishedPeer;
    private readonly long[] _decoded = new long[1 << Bits];
    private int _notReceived, _repeated, _badDecode;
    private long _lastDisplayed;
    private const int Bits = 14, Cell = 48, Cells = Bits + 2;
    private static int ClockLeft(int width) => Math.Max(0, (width - Cell * Cells) / 2);
    private int _sourceWidth, _sourceHeight, _received, _count, _invalid;
    private ScreenFrame? _last;
    private long _begin, _end;
    private bool _started;
    private static readonly int ClientWidth = Environment.GetEnvironmentVariable("SS_TEST_WIDE") == "1" ? 1040 : 450;
    private static readonly int ClientHeight = ClientWidth == 1040 ? 660 : 290;
    private int _patches, _renderCalls, _ticks;
    private long _firstBytes, _lastBytes, _firstVideo, _lastVideo;
    private ScreenSession? _sender;

    // Measure the capture and encoder separately on the live source. The
    // latency of the receiver is measured only by the clock observer below.
    internal static void ProfileVideo(CancellationToken ct)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var marker = new MotionCheck(null, 0);
        var ticking = Task.Factory.StartNew(() => marker.DrawClock(cancel.Token), ct,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try { MeasureEncoder(ct); }
        finally { cancel.Cancel(); ticking.GetAwaiter().GetResult(); }
    }

    private static void MeasureEncoder(CancellationToken ct)
    {
        const int warmup = 40, count = 320;
        using var source = new MovingDesktop();
        var initial = source.Next();
        using var encoder = new MediaTransform(true, initial.Width, initial.Height);
        using var clock = new FrameClock(64);
        byte[] yuv = new byte[initial.Width * initial.Height * 3 / 2];
        var capture = new double[count];
        var convert = new double[count];
        var encode = new double[count];
        var total = new double[count];
        for (int i = -warmup; i < count; i++)
        {
            clock.Wait(ct);
            long t0 = Stopwatch.GetTimestamp();
            var frame = source.Next();
            long t1 = Stopwatch.GetTimestamp();
            Nv12Pixels.Encode(frame, yuv);
            long t2 = Stopwatch.GetTimestamp();
            byte[] output = encoder.Convert(yuv, ct);
            long t3 = Stopwatch.GetTimestamp();
            if (output.Length == 0) throw new InvalidDataException("No encoder output");
            if (i < 0) continue;
            capture[i] = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            convert[i] = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
            encode[i] = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
            total[i] = Stopwatch.GetElapsedTime(t0, t3).TotalMilliseconds;
        }
        foreach (var (name, data) in new[] { ("capture", capture), ("nv12", convert), ("encode", encode), ("total", total) })
        {
            Array.Sort(data);
            Console.WriteLine($"profile {name} ms p50={data[count/2]:F2} p95={data[count*95/100]:F2} max={data[^1]:F2} over16ms={data.Count(x => x > 1000d/60)}/{count}");
        }
    }

    internal void TrackPublishedPeer(Process owner, nint window)
    {
        if (state != null || window == 0 || NativeChecks.Find(owner, "QUIC test · 화면 보기") != window)
            throw new InvalidOperationException("Test viewer expected");
        if (GetSystemMetrics(0) < ClientWidth + 1160 || GetSystemMetrics(1) < 880)
            throw new InvalidOperationException("Duplex verification needs space for two unobstructed viewers.");
        _publishedPeer = (window, owner.Id);
    }

    internal static void Run(DeviceSession state, ScreenSession? sender, ChatConnection viewer, int seconds, CancellationToken token,
        MotionCheck? publishedPeer = null)
    {
        var test = new MotionCheck(state, seconds, publishedPeer);
        test.Panel.Bind(DuxelApp.RequestFrame, DuxelApp.Exit);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var watchdog = token.Register(DuxelApp.Exit);
        var clock = new Thread(() => test.DrawClock(done.Token)) { IsBackground = true };
        clock.Start();
        test._sender = publishedPeer != null ? state.Screen : sender;
        viewer.ScreenReceived += test.CountFrame;
        sender?.Start(false);
        using var process = Process.GetCurrentProcess();
        var cycles = NativeChecks.Cycles(process);
        var start = Stopwatch.GetTimestamp();
        var allocated = GC.GetTotalAllocatedBytes();
        try
        {
            DuxelWindowsApp.Run(new DuxelAppOptions
            {
                Design = SimplyShareTheme.Design,
                Window = new() { Title = WindowTitle, WindowCreated = test.StartObserver, Width = ClientWidth, Height = ClientHeight,
                    CenterOnScreen = true, VSync = false },
                Renderer = SimplyShareTheme.ViewerRenderer,
                Font = SimplyShareTheme.CompactFont,
                Frame = new() { EnableIdleFrameSkip = true, LineHeightScale = 1.2f },
                Screen = test
            });
        }
        finally
        {
            test.Panel.Dispose();
            done.Cancel();
            clock.Join();
            test.FinishObserver();
            publishedPeer?.FinishObserver();
            viewer.ScreenReceived -= test.CountFrame;
        }
        var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Console.WriteLine($"test process cycles={NativeChecks.Cycles(process)-cycles} allocated={(GC.GetTotalAllocatedBytes()-allocated)/elapsed/1048576:F1} MiB/s (excludes observer)");
        if (test._sender != null)
            Console.WriteLine($"screen_payload={(test._lastBytes-test._firstBytes)*8.0/(seconds*1e6):F2} Mbps h264={test._lastVideo-test._firstVideo}");
        Console.WriteLine($"clock={test._ticks} draws={test._renderCalls} patches={test._patches}");
        if (publishedPeer != null)
        {
            Console.WriteLine("duplex: signed Native AOT viewer");
            publishedPeer.Report();
            Console.WriteLine("duplex: Duxel peer viewer");
        }
        test.Report();
    }

    private void FinishObserver()
    {
        try { _reading?.GetAwaiter().GetResult(); }
        finally { _observer?.Dispose(); }
    }

    private void CountFrame(ScreenSignal signal, ScreenFrame? frame)
    {
        if (frame == null) return;
        var now = Stopwatch.GetTimestamp();
        if (_sender != null && (_begin == 0 || now < _begin))
        {
            _firstBytes = _sender.SentBytes;
            _firstVideo = _sender.SentVideoCount;
        }
        if (InWindow(now))
        {
            if (_sender != null)
            {
                _lastBytes = _sender.SentBytes;
                _lastVideo = _sender.SentVideoCount;
            }
            Interlocked.Increment(ref _received);
            var rgb = state!.Screen!.State.Remote!;
            int id = ReadMarker(rgb,0,0,rgb.Width,rgb.Height,_sourceWidth,_sourceHeight);
            if (id < 0) _badDecode++;
            else Volatile.Write(ref _decoded[id], Volatile.Read(ref _timestamps[id]));
            if (frame.IsPatch) Interlocked.Increment(ref _patches);
        }
    }

    private bool InWindow(long now) => _begin > 0 && now >= _begin && now < _end;

    public override void Render(UiImmediateContext ui)
    {
        Panel.Render(ui);
        var now = Stopwatch.GetTimestamp();
        if (InWindow(now)) _renderCalls++;
        if (!_started)
        {
            _started = true;
            _begin = now + Stopwatch.Frequency * 2;
            _end = _begin + Stopwatch.Frequency * seconds;
            if (reverse != null)
            {
                reverse._end = _end;
                reverse._begin = _begin;
            }
            _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(seconds + 2.2)); DuxelApp.Exit(); });
        }
        var frame = state!.Screen!.State.Remote;
        if (frame == null || ReferenceEquals(frame, _last)) return;
        _last = frame;
        if (InWindow(now)) _count++;
    }

    // Observe desktop composition without forcing a blocking GPU capture on each Duxel draw.
    private void StartObserver(nint handle)
    {
        // Keep the measurement window out of the active workspace and ignore clicks.
        EnableWindow(handle, 0);
        SetWindowPos(handle, -1, Math.Max(0, GetSystemMetrics(0) - ClientWidth - 48),
            Math.Max(0, GetSystemMetrics(1) - ClientHeight - 176), 0, 0, 0x11);
        LaunchObserver(handle, Environment.ProcessId);
        if (reverse?._publishedPeer is { } peer)
        {
            SetWindowPos(peer.Window, -1, 32, GetSystemMetrics(1) - 836, 0, 0, 0x11);
            reverse.LaunchObserver(peer.Window, peer.Owner, seconds);
        }
    }

    private void LaunchObserver(nint handle, int owner, int? measure = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        start.ArgumentList.Add("--observe-motion");
        start.ArgumentList.Add(owner.ToString());
        start.ArgumentList.Add(handle.ToString());
        if (measure != null) start.ArgumentList.Add(measure.Value.ToString());
        var process = _observer = Process.Start(start)!;
        _reading = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("marker ")) { Console.WriteLine(line); continue; }
                var fields = line.Split(' ');
                if (fields.Length != 2 || !long.TryParse(fields[0], out long drawn) || !InWindow(drawn)) continue;
                int id = int.Parse(fields[1]);
                Record(drawn, id);
            }
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new Exception($"Motion observer exited {process.ExitCode}");
        });
    }

    private void Record(long drawn, int id)
    {
        if (!InWindow(drawn)) return;
        if (id < 0) { _invalid++; return; }
        long stamp = Volatile.Read(ref _timestamps[id]);
        if (stamp == 0 || stamp > drawn || drawn-stamp>Stopwatch.Frequency) { _invalid++; return; }
        if (stamp <= _lastDisplayed) { _repeated++; return; }
        if (Volatile.Read(ref _decoded[id]) != stamp) { _notReceived++; return; }
        _lastDisplayed = stamp;
        _displayed.Add((drawn, Stopwatch.GetElapsedTime(stamp, drawn).TotalMilliseconds));
    }

    // With the published app on the receiving side the only observer is the desktop compositor.
    // Validate each clock ID against actual input to the encoder. No app counters are inferred.
    internal ScreenFrame SourceFrame(MovingDesktop desktop)
    {
        var rgb = desktop.Next();
        if (InWindow(Stopwatch.GetTimestamp()))
        {
            _last = rgb;
            Interlocked.Increment(ref _received);
            int id = ReadMarker(rgb,0,0,rgb.Width,rgb.Height,_sourceWidth,_sourceHeight);
            if (id < 0) _badDecode++;
            else Volatile.Write(ref _decoded[id], Volatile.Read(ref _timestamps[id]));
        }
        return rgb;
    }

    internal async Task MeasurePublishedAsync(Process receiver, nint window, ScreenSession sender, CancellationToken token)
    {
        if (state != null || window == 0 || NativeChecks.Find(receiver, "QUIC test · 화면 보기") != window)
            throw new InvalidOperationException("Test viewer expected");
        using var done = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clock = new Thread(() => DrawClock(done.Token)) { IsBackground = true };
        clock.Start();
        SetWindowPos(window, -1, Math.Max(0, GetSystemMetrics(0) - 1088),
            Math.Max(0, GetSystemMetrics(1) - 836), 0, 0, 0x11);
        LaunchObserver(window,receiver.Id,seconds);
        try
        {
            await Task.Delay(2300,token);
            var cycles = NativeChecks.Cycles(receiver);
            long size = sender.SentBytes, videos = sender.SentVideoCount;
            _begin = Stopwatch.GetTimestamp();
            _end = _begin + seconds * Stopwatch.Frequency;
            await Task.Delay(TimeSpan.FromSeconds(seconds),token);
            cycles = NativeChecks.Cycles(receiver) - cycles;
            Console.WriteLine($"Native AOT receiver cycles={cycles} cycles_per_source={cycles/Math.Max(1u,(uint)_received)} payload={(sender.SentBytes-size)*8.0/seconds/1e6:F2} Mbps h264={sender.SentVideoCount-videos} clock={_ticks}");
            NativeChecks.ReportMemory(receiver,"viewer");
        }
        finally
        {
            done.Cancel();
            clock.Join();
            await _reading!.WaitAsync(TimeSpan.FromSeconds(5),token);
            _observer!.Dispose();
        }
        Report();
    }

    internal static void Observe(int owner, nint window, int? measure = null)
    {
        SetThreadDpiAwarenessContext(-4);
        using var parent = Process.GetProcessById(owner);
        if (measure != null)
        {
            string app = parent.MainModule!.FileName;
            if (measure is < 3 or > 45 || Path.GetFileName(app) != SimplyShare.Core.UpdateBundle.Executable)
                throw new InvalidOperationException("Unknown receiver");
            SimplyShare.Core.UpdateBundle.Verify(Path.GetDirectoryName(app)!);
        }
        else if (parent.MainModule?.FileName != Environment.ProcessPath) throw new InvalidOperationException();
        GetWindowThreadProcessId(window, out int pid);
        var title = new System.Text.StringBuilder(128);
        GetWindowTextW(window, title, title.Capacity);
        if (pid != owner || title.ToString() != (measure == null ? WindowTitle : "QUIC test · 화면 보기")) throw new InvalidOperationException("Window mismatch");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(measure + 3 ?? 150));
        ObserveCore(parent, window, (stamp,id) => Console.WriteLine($"{stamp} {id}"), limit.Token);
    }

    private static void ObserveCore(Process parent, nint window, Action<long,int> seen, CancellationToken token)
    {
        using var desktop = new DesktopDuplication();
        byte[]? reuse = null;
        int last = -1;
        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        int sample = 0;
        var deadline = Stopwatch.StartNew();
        while (!token.IsCancellationRequested && deadline.Elapsed.TotalSeconds < 150 && !parent.HasExited && IsWindow(window) != 0)
        {
            var image = desktop.Next(reuse);
            if (image == null) continue;
            reuse = image.Pixels;
            var origin = new System.Drawing.Point();
            if (ClientToScreen(window, ref origin) == 0) break;
            if (GetClientRect(window,out var rect) == 0 || rect.W<=0 || rect.H<=ScreenPanel.ToolbarHeight) continue;
            var view = ScreenInput.Fit(new(0, ScreenPanel.ToolbarHeight, rect.W, rect.H - ScreenPanel.ToolbarHeight),
                image.Width, image.Height);
            double scaleX = image.Width / (double)width, scaleY=image.Height / (double)height;
            if (++sample == 500)
                Console.WriteLine($"marker client {rect.W}x{rect.H}, viewport {view.Width}x{view.Height}, clock {Cells} cells");
            int id = ReadMarker(image,(origin.X+view.X)*scaleX,(origin.Y+view.Y)*scaleY,view.Width*scaleX,view.Height*scaleY,width,height);
            if (last == id && id >= 0) continue;
            seen(Stopwatch.GetTimestamp(), id);
            last = id;
        }
    }

    // Two known reference cells calibrate each row. Only timestamps previously
    // decoded from the QUIC stream and increasing in time are counted.
    private static int ReadMarker(ScreenFrame image, double left, double top, double w, double h, int width, int height)
    {
        if (width<=0 || height<=0) return -1;
        int y = (int)(top + Cell * .5 * h / height);
        int id = 0, high = 0, low = 0;
        for (int j = 0; j < Cells; ++j)
        {
            int x = (int)(left + (ClockLeft(width) + (j + .5) * Cell) * w / width);
            if ((uint)y >= image.Height || (uint)x >= image.Width) return -1;
            int value = image.Pixels[4 * (y * image.Width + x)];
            if (j == 0) { high = value; continue; }
            if (j == 1) { low = value; if (high - low < 85) return -1; continue; }
            if (Math.Min(Math.Abs(high - value),Math.Abs(value - low)) > (high-low)*.35) return -1;
            if (value * 2 > high + low) id |= 1 << (j - 2);
        }
        return id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Client { public int X,Y,W,H; }
    [DllImport("user32")] private static extern int GetClientRect(nint window, out Client rect);
    [DllImport("user32")] private static extern int EnableWindow(nint window, int enabled);
    [DllImport("user32")] private static extern int SetWindowPos(nint w, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32")] private static extern int IsWindow(nint window);
    [DllImport("user32")] private static extern int ClientToScreen(nint window, ref System.Drawing.Point point);
    [DllImport("user32")] private static extern int GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint window, System.Text.StringBuilder text, int size);

    private void Report()
    {
        var frames = _displayed.ToArray();
        string counters = state == null ? $"source={_received}" : $"decoded={_received} rendered={_count}";
        Console.WriteLine($"desktop={_sourceWidth}x{_sourceHeight} stream={_last?.Width}x{_last?.Height} seconds={seconds} {counters} distinct={frames.Length} invalid={_invalid} unmatched={_notReceived} repeated={_repeated} unreadable={_badDecode}");
        if (_badDecode != 0)
            Console.WriteLine($"Marker unreadable in {_badDecode} {(state == null ? "source frames before encoding" : "received frames after decoding")}. No missing frames are inferred or counted.");
        if (frames.Length < 2) throw new InvalidDataException("No continuous marker in receiver framebuffer");
        var delays = frames.Select(f => f.Delay).Order().ToArray();
        var gaps = frames.Zip(frames.Skip(1), (a,b) => Stopwatch.GetElapsedTime(a.Time,b.Time).TotalMilliseconds).Order().ToArray();
        var perSecond = Enumerable.Range(0,seconds).Select(i => frames.Count(f => (f.Time-_begin)/Stopwatch.Frequency == i)).ToArray();
        Console.WriteLine($"fps={frames.Length/(double)seconds:F2} delay_p50={delays[delays.Length/2]:F1}ms delay_p95={delays[(int)(delays.Length*.95)]:F1}ms gap_p95={gaps[(int)(gaps.Length*.95)]:F1}ms gap_max={gaps[^1]:F1}ms per_second={string.Join(',',perSecond)}");
        if (frames.Length > _received || state != null && frames.Length > _count) throw new InvalidDataException("More presentations than incoming frames");
        if (frames.Length < seconds * ScreenSession.TargetFps || perSecond.Min() < ScreenSession.TargetFps)
            throw new InvalidDataException("At least one measured second fell below the display target.");
        Console.WriteLine($"PASS >= {ScreenSession.TargetFps} distinct presentations in each of {seconds} seconds");
    }

    private void DrawClock(CancellationToken token)
    {
        SetThreadDpiAwarenessContext(-4);
        _sourceWidth = GetSystemMetrics(0);
        _sourceHeight = GetSystemMetrics(1);
        if (reverse != null)
        {
            reverse._sourceWidth = _sourceWidth;
            reverse._sourceHeight = _sourceHeight;
        }
        // Avoid the desktop corner commonly covered by overlays. Both observers
        // sample the same fixed position for the entire run, even during stalls.
        var window = CreateWindowExW(0x08000088, "STATIC", "SimplyShare clock", 0x90000000,
            ClockLeft(_sourceWidth), 0, Cell*Cells, Cell, 0,0,0,0);
        if (window == 0) return;
        EnableWindow(window, 0);
        var dc = GetDC(window);
        var back = CreateCompatibleDC(dc);
        var bmp = CreateCompatibleBitmap(dc,Cell*Cells,Cell);
        var old = SelectObject(back,bmp);
        try
        {
            int id = 0;
            while (!token.IsCancellationRequested)
            {
                while (PeekMessageW(out var msg,0,0,0,1) != 0) DispatchMessageW(ref msg);
                id = (id + 1) & (_timestamps.Length - 1);
                int gray = id ^ (id >> 1);
                for (int i = 0; i < Cells; i++)
                    PatBlt(back,i*Cell,0,Cell,Cell,i == 0 || i >= 2 && ((gray >> (i-2)) & 1) != 0 ? 0xFF0062u : 0x42u);
                if (InWindow(Stopwatch.GetTimestamp())) _ticks++;
                Volatile.Write(ref _timestamps[gray], Stopwatch.GetTimestamp());
                BitBlt(dc,0,0,Cell*Cells,Cell,back,0,0,0xCC0020);
                GdiFlush();
                if (DwmFlush() != 0) Thread.Sleep(5);
            }
        }
        finally
        {
            SelectObject(back,old);
            DeleteObject(bmp);
            DeleteDC(back);
            ReleaseDC(window,dc);
            DestroyWindow(window);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size=48)] private struct Message { }
    [DllImport("user32")] private static extern nint SetThreadDpiAwarenessContext(nint mode);
    [DllImport("user32")] private static extern int GetSystemMetrics(int kind);
    [DllImport("user32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint CreateWindowExW(uint ex,string cls,string title,uint style,int x,int y,int w,int h,nint parent,nint menu,nint app,nint param);
    [DllImport("user32")] private static extern int PeekMessageW(out Message msg,nint hwnd,uint min,uint max,uint flags);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32")] private static extern int DestroyWindow(nint window);
    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window,nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleBitmap(nint dc,int width,int height);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32")] private static extern int DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern int DeleteDC(nint dc);
    [DllImport("gdi32")] private static extern int PatBlt(nint dc,int x,int y,int w,int h,uint op);
    [DllImport("gdi32")] private static extern int BitBlt(nint dc,int x,int y,int w,int h,nint source,int sx,int sy,uint op);
    [DllImport("gdi32")] private static extern int GdiFlush();
    [DllImport("dwmapi")] private static extern int DwmFlush();
}

// Stress the codec with full-frame scrolling, preserving the live clock at the top.
internal sealed class MovingDesktop(bool pan = true) : IDisposable
{
    private readonly DesktopDuplication _source = new();
    private byte[]? _scratch;
    private byte[]? _old;
    private int _step;
    private readonly bool _exerciseRepeat = Environment.GetEnvironmentVariable("SS_TEST_DUPLICATE") == "1";
    private readonly Lock _gate = new();
    private bool _disposed;
    internal ScreenFrame Next()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Capture();
        }
    }
    private ScreenFrame Capture()
    {
        ScreenFrame? frame;
        do { frame = _source.Next(_scratch); } while (frame == null && ++_misses < 30);
        if (frame == null) throw new TimeoutException();
        _misses = 0;
        _step++;
        if (!pan && _old != null && _exerciseRepeat && _step == 360)
        {
            _old.CopyTo(frame.Pixels, 0);
            Console.WriteLine($"repeated source at {_step}");
        }
        if (pan) Shift(frame);
        // Match ScreenSession's DXGI path. A suppressed frame does not release the
        // previous image, which is still the reference for the next XOR patch.
        if (_old == null || !frame.Pixels.AsSpan().SequenceEqual(_old))
        {
            _scratch = _old;
            _old = frame.Pixels;
        }
        return frame;
    }

    private void Shift(ScreenFrame frame)
    {
        var offset = (_step * 13 % frame.Width) * 4;
        Span<byte> tail = stackalloc byte[frame.Stride];
        for (int y = 48; y < frame.Height; y++)
        {
            var row = frame.Pixels.AsSpan(y * frame.Stride, frame.Stride);
            row[..offset].CopyTo(tail);
            row[offset..].CopyTo(row);
            tail[..offset].CopyTo(row[^offset..]);
        }
    }
    private int _misses;
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _source.Dispose();
        }
    }
}
