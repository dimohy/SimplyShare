using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SimplyShare.AppHost;
using SimplyShare.Core;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;
using SimplyShare.Services;

// Messages are sent only to windows owned by this test's verified Native AOT child.
internal static class NativeChecks
{
    internal const uint Close=0x10, Tray=0x8001, Command=0x111;
    internal static nint Find(Process process,string title)
    {
        nint match=0;
        EnumWindows((window,_) =>
        {
            GetWindowThreadProcessId(window,out int pid);
            if (pid != process.Id) return true;
            var text=new StringBuilder(160);
            GetWindowTextW(window,text,text.Capacity);
            if (!text.ToString().StartsWith(title,StringComparison.Ordinal)) return true;
            if (title=="SimplyShare" && text.ToString()!=title) return true;
            match=window;
            return false;
        },0);
        return match;
    }

    internal static void Post(Process owner,nint window,uint message,nuint w=0,nint l=0)
    {
        GetWindowThreadProcessId(window,out int pid);
        if (pid!=owner.Id || owner.HasExited || !PostMessageW(window,message,w,l)) throw new InvalidOperationException("window target");
    }

    [DllImport("user32")]
    private static extern bool GetClientRect(nint hwnd, out System.Drawing.Rectangle rect);

    internal static async Task ClickAsync(Process owner, nint main, int x, int y, CancellationToken ct, int width = 360, int height = 520)
    {
        // Only the test child receives these client-area messages. Never move the user's pointer.
        if (!GetClientRect(main, out var area)) throw new InvalidOperationException("client area");
        nint point = x * area.Width / width | ((y * area.Height / height) << 16);
        Post(owner, main, 0x200, 0, point);
        await Task.Delay(70, ct);
        Post(owner, main, 0x201, 1, point);
        await Task.Delay(80, ct);
        Post(owner, main, 0x202, 0, point);
        await Task.Delay(160, ct);
    }

    internal static async Task WaitAsync(Func<bool> predicate, string name, CancellationToken ct, int ms=5000)
    {
        var elapsed=Stopwatch.StartNew();
        while(!predicate())
        {
            if (elapsed.ElapsedMilliseconds>ms) throw new TimeoutException(name);
            await Task.Delay(35,ct);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStats
    {
        internal uint Size,Faults;
        internal nuint PeakWorkingSet,WorkingSet,PeakPaged,Paged,PeakNonPaged,NonPaged,PageFile,PeakPageFile,PrivateCommit,PrivateWorkingSet;
        internal ulong SharedCommit;
    }

    [DllImport("kernel32",EntryPoint="K32GetProcessMemoryInfo",SetLastError=true)]
    private static extern bool Memory(nint process, ref MemoryStats counters,uint bytes);

    [DllImport("kernel32", SetLastError=true)]
    private static extern bool QueryProcessCycleTime(nint process, out ulong cycles);

    internal static ulong Cycles(Process process)
    {
        if (!QueryProcessCycleTime(process.Handle, out ulong cycles)) throw new System.ComponentModel.Win32Exception();
        return cycles;
    }

    internal static void ReportMemory(Process process,string stage)
    {
        var counters = new MemoryStats { Size = (uint)Marshal.SizeOf<MemoryStats>() };
        if (!Memory(process.Handle,ref counters,counters.Size)) throw new System.ComponentModel.Win32Exception();
        Console.WriteLine($"native memory {stage} workingSet={counters.WorkingSet/1048576d:F1}MiB privateWorkingSet={counters.PrivateWorkingSet/1048576d:F1}MiB privateCommit={counters.PrivateCommit/1048576d:F1}MiB");
    }

    internal static async Task RunAsync(string exe, DirectoryInfo root, CancellationToken ct, int seconds = 0, bool nativeSource = false)
    {
        string app=Path.GetFullPath(exe);
        var version=UpdateBundle.Verify(Path.GetDirectoryName(app)!).Version;
        if (Path.GetFileName(app)!=UpdateBundle.Executable || Process.GetProcessesByName("SimplyShare").Length!=0)
            throw new InvalidOperationException("A local instance must not be running");
        var settings = new SettingsService();
        await settings.LoadAsync(ct);
        if (!settings.Settings.IsSetupCompleted) throw new InvalidOperationException("Complete native setup before running interactive tests");
        using var listener = new UdpClient();
        listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Client.Bind(new IPEndPoint(IPAddress.Any,settings.Settings.DiscoveryPort));
        var local=new LocalSettings("QUIC test",FeatureChecks.FreePort(),root.FullName);
        var client=new TransferClient(local) { InstallDirectory = root.FullName, InstalledVersion = new Version(1,0,0) };
        var clock=Stopwatch.StartNew();
        using var process=Process.Start(new ProcessStartInfo(app)
        {
            WorkingDirectory=Path.GetDirectoryName(app)!, UseShellExecute=false, WindowStyle=ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException();
        try
        {
            var addresses=NetworkInterface.GetAllNetworkInterfaces().SelectMany(n=>n.GetIPProperties().UnicastAddresses)
                .Select(u=>u.Address).ToHashSet();
            DiscoveryMessage? beacon;
            UdpReceiveResult result;
            do
            {
                result=await listener.ReceiveAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8),ct);
                beacon=JsonSerializer.Deserialize(result.Buffer,AppJsonContext.Default.DiscoveryMessage);
            } while(!addresses.Contains(result.RemoteEndPoint.Address) || beacon?.Type!=DiscoveryMessageType.Discovery
                || beacon.DeviceId!=settings.Settings.DeviceId || beacon.Version!=version.ToString() || !QuicTransport.ValidPin(beacon.CertificateHash));
            var native=new DeviceInfo { DeviceId=beacon.DeviceId, Nickname=beacon.Nickname, Version=beacon.Version,
                IpAddress=result.RemoteEndPoint.Address.ToString(), Port=beacon.Port, CertificateHash=beacon.CertificateHash };
            Console.WriteLine($"PASS native {version} local UDP announcement after {clock.ElapsedMilliseconds}ms");
            nint main=0;
            await WaitAsync(()=>(main=Find(process,"SimplyShare"))!=0,"main window",ct);
            Console.WriteLine($"PASS native main window created after {clock.ElapsedMilliseconds}ms");
            await Task.Delay(800,ct);
            ReportMemory(process,"idle");
            if (Environment.GetEnvironmentVariable("SS_TEST_SETTLE") == "1")
            {
                var idleCycles = Cycles(process);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                Console.WriteLine($"native idle cycles over 30s={Cycles(process)-idleCycles}");
                ReportMemory(process,"idle30s");
            }
            Post(process,main,Close);
            await WaitAsync(()=>!IsWindowVisible(main),"hide to tray",ct);
            await Task.Delay(350,ct);
            ReportMemory(process,"tray");
            Post(process,main,Tray,1,0x202);
            await WaitAsync(()=>IsWindowVisible(main),"tray restore",ct);
            Console.WriteLine("PASS native close to tray and tray callback restores main");
            Post(process,main,0x112,0xf020);
            await WaitAsync(()=>!IsWindowVisible(main),"minimize to tray",ct);
            Post(process,main,Tray,1,0x405);
            await WaitAsync(()=>IsWindowVisible(main),"notification restore",ct);
            Console.WriteLine("PASS native minimize to tray and notification click callback restores main");
            nint settingsWindow=0;
            Post(process,main,Command,0x2001);
            await WaitAsync(()=>(settingsWindow=Find(process,"SimplyShare - 설정"))!=0,"tray settings",ct);
            await Task.Delay(260,ct);
            Post(process,settingsWindow,Close);
            await WaitAsync(()=>Find(process,"SimplyShare - 설정")==0,"close settings",ct);
            Console.WriteLine("PASS native settings from tray and dismiss without saving");
            Post(process,main,Close);
            await WaitAsync(()=>!IsWindowVisible(main),"tray before chat",ct);

            using var channel=await client.ConnectChatAsync(native,ct);
            if (nativeSource)
            {
                await CheckNativeSourceAsync(process, main, native, local, channel, seconds, ct);
                Post(process,main,Command,0x2002);
                await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8),ct);
                if (process.ExitCode!=0) throw new InvalidOperationException($"Exit code {process.ExitCode}");
                Console.WriteLine("PASS native sender tray exit");
                return;
            }
            int sequence=0;
            bool videoDisabled=false;
            ScreenFrame MovingFrame()
            {
                const int w=640,h=360;
                var data=new byte[w*h*4];
                uint shade=(uint)(30 + (Interlocked.Increment(ref sequence)*23)%192);
                MemoryMarshal.Cast<byte,uint>(data.AsSpan()).Fill(0xff000000u | (shade*0x10101));
                return new(w,h,data);
            }
            var motion = seconds > 0 ? new MotionCheck(null,seconds) : null;
            using var desktop = motion != null ? new MovingDesktop(Environment.GetEnvironmentVariable("SS_TEST_PAN") == "1") : null;
            using var session=new ScreenSession(channel,()=>{},motion == null ? MovingFrame : () => motion.SourceFrame(desktop!));
            channel.ScreenReceived+=(message,_) => { if (message==ScreenSignal.VideoDisabled) Volatile.Write(ref videoDisabled,true); };
            channel.StartReceiveLoop();
            await WaitAsync(()=>session.State.Supported && session.State.ViewerSupported,"QUIC negotiated while hidden",ct);
            await channel.SendTextAsync("로컬 동작 확인",local.Settings.Nickname,local.Settings.DeviceId,local.Settings.TransferPort,ct);
            await Task.Delay(250,ct);
            if (Find(process, "QUIC test (")!=0 || IsWindowVisible(main)) throw new InvalidOperationException("incoming chat opened a window");
            Console.WriteLine("PASS native hidden QUIC negotiation and incoming chat without opening a chat window");
            session.ToggleRequest();
            await WaitAsync(()=>IsWindowVisible(main),"incoming share request should restore main",ct);
            await Task.Delay(250, ct);
            if (session.State.Remote != null) throw new InvalidDataException("unapproved display");
            await ClickAsync(process, main, 263, 314, ct);
            await WaitAsync(() => !session.State.Waiting, "refuse sharing", ct);
            Console.WriteLine("PASS native share request restores hidden main and refusal grants no access");
            await ClickAsync(process, main, 88, 314, ct);
            await ClickAsync(process, main, 263, 314, ct);
            if (session.State.Remote != null || session.State.Requested) throw new InvalidDataException("cancelled share");
            Console.WriteLine("PASS native start sharing cancelled before first desktop frame");
            await ClickAsync(process, main, 261, 314, ct);
            await WaitAsync(() => session.State.Requested, "outbound native request", ct);
            session.Start(true);
            nint viewer = 0;
            await WaitAsync(() => (viewer = Find(process, "QUIC test · 화면 보기")) != 0 && IsWindowVisible(viewer), "native viewer", ct);
            Console.WriteLine("PASS native request automatically opens dedicated viewer after remote acceptance");
            if (motion != null)
                await motion.MeasurePublishedAsync(process, viewer, session, ct);
            else await Task.Delay(1800,ct);
            if (Volatile.Read(ref videoDisabled) || motion == null && session.SentVideoCount<30 || !channel.IsConnected || process.HasExited)
                throw new InvalidDataException($"native decoder unavailable: disabled={videoDisabled} sent={session.SentVideoCount}");
            Console.WriteLine($"PASS native QUIC stream, H264 packets: {session.SentVideoCount} packets without decoder fallback");
            ReportMemory(process,"video");
            if (Environment.GetEnvironmentVariable("SS_TEST_VIEW_INPUT") == "1")
                await CheckViewerInputAsync(process, main, viewer, channel, local, ct);
            await ClickAsync(process, main, 261, 274, ct);
            nint chat = 0;
            await WaitAsync(() => (chat = Find(process, "QUIC test (")) != 0 && IsWindowVisible(chat), "open chat", ct);
            await Task.Delay(370, ct);
            Post(process, chat, Close);
            await WaitAsync(() => Find(process, "QUIC test (") == 0, "close chat", ct);
            if (!session.State.Sharing || !IsWindowVisible(viewer)) throw new InvalidDataException("chat interrupted sharing");
            Console.WriteLine("PASS native chat opens on demand and closing it preserves the live viewer");
            await ClickAsync(process, viewer, 944, 23, ct, 1040, 660);
            await WaitAsync(() => IsZoomed(viewer), "maximize viewer", ct);
            Post(process, viewer, 0x112, 0xf120);
            await WaitAsync(() => !IsZoomed(viewer), "restore viewer", ct);
            Post(process, viewer, Close);
            await WaitAsync(() => !session.State.Sharing && Find(process,"QUIC test · 화면 보기") == 0,"close viewer stops remote stream",ct);
            Console.WriteLine("PASS native maximize, restore and viewer close stops remote stream");
            await Task.Delay(250,ct);
            ReportMemory(process,"after-close");
            if (Environment.GetEnvironmentVariable("SS_TEST_SETTLE") == "1")
            {
                await Task.Delay(2500,ct);
                ReportMemory(process,"viewer-closed-settled");
            }
            if (Environment.GetEnvironmentVariable("SS_TEST_ROUNDS") == "1")
            {
                const int rounds = 6;
                for (int round = 1; round <= rounds; round++)
                {
                    await ClickAsync(process, main, 254, 314, ct);
                    await WaitAsync(() => session.State.Requested, "request again", ct);
                    session.Start(true);
                    await WaitAsync(() => (viewer = Find(process, "QUIC test · 화면 보기")) != 0 && IsWindowVisible(viewer), "open viewer again", ct);
                    await Task.Delay(950, ct);
                    if (!session.State.Sharing || Volatile.Read(ref videoDisabled)) throw new InvalidDataException($"stream {round}");
                    Post(process, viewer, Close);
                    await WaitAsync(() => !session.State.Sharing && Find(process, "QUIC test · 화면 보기") == 0, "stop again", ct);
                    await Task.Delay(300,ct);
                    ReportMemory(process,"round" + round);
                }
                Console.WriteLine($"PASS native viewer reopened and closed {rounds} more times");
            }
            await ClickAsync(process, main, 81, 274, ct);
            nint picker = 0;
            await WaitAsync(() => (picker = Find(process,"전송할 파일 선택")) != 0, "main file selection", ct);
            Post(process, picker, Close);
            await WaitAsync(() => Find(process,"전송할 파일 선택") == 0, "cancel file picker", ct);
            Console.WriteLine("PASS native main file selection opens and cancels");
            await CheckSendFileAsync(process, main, root, local, native, ct);
            var pending = client.SendTextAsync(native, "수신 거절 시험", ct);
            nint dialog = 0;
            await WaitAsync(() => (dialog = Find(process,"전송 요청")) != 0, "incoming offer", ct);
            await Task.Delay(250, ct);
            await ClickAsync(process, dialog, 239, 196, ct, 390, 230);
            try { await pending.WaitAsync(TimeSpan.FromSeconds(4), ct); throw new InvalidDataException("accepted refused text"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await WaitAsync(() => Find(process,"전송 요청") == 0, "dismiss offer", ct);
            Console.WriteLine("PASS native receiver refused text in dialog, sender observed rejection");
            string stage=await client.RequestUpdateAsync(native,ct) ?? throw new InvalidDataException("native update server refused");
            try
            {
                if (UpdateBundle.Verify(Path.Combine(stage,AutoUpdater.Next)).Version!=version)
                    throw new InvalidDataException("native update version");
            }
            finally { AutoUpdater.Discard(stage); }
            Console.WriteLine("PASS native signed release served and received over QUIC");
            Post(process,main,Command,0x2002);
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8),ct);
            if (process.ExitCode!=0) throw new InvalidOperationException($"Exit code {process.ExitCode}");
            Console.WriteLine("PASS native tray exit closed process");
        }
        finally
        {
            if(!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
    }

    // The standard Windows Open dialog sends files from the real main window.
    // Only accept the generated test payload from the signed child on this PC.
    private static async Task CheckSendFileAsync(Process process, nint main, DirectoryInfo root, LocalSettings local,
        DeviceInfo native, CancellationToken ct)
    {
        const string filename = "공유 자료 1.txt";
        var source = Path.Combine(root.FullName, filename);
        var payload = new byte[2 * 65536 + 17];
        Random.Shared.NextBytes(payload);
        await File.WriteAllBytesAsync(source, payload, ct);
        local.Settings.NetworkRanges = [native.IpAddress, "127.0.0.1"];
        local.Settings.DownloadPath = root.CreateSubdirectory("받은 자료").FullName;
        using var incoming = new TransferService(local);
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        incoming.TransferRequested += request => Task.FromResult(request.SenderDeviceId == native.DeviceId &&
            request.CertificateHash == native.CertificateHash && request.Files is [{ RelativePath: filename }] &&
            request.TotalSize == payload.Length);
        incoming.FilesReceived += (_, _, paths) => done.TrySetResult(paths.Single());
        await incoming.StartServerAsync(ct);
        try
        {
            await ClickAsync(process, main, 81, 274, ct);
            nint picker = 0;
            await WaitAsync(() => (picker = Find(process, "전송할 파일 선택")) != 0, "open file picker", ct);
            await Task.Delay(270, ct);
            nint edit = 0;
            const int FileNameCombo = 0x47c, FileNameEdit = 0x480;
            EnumChildWindows(picker, (child, _) =>
            {
                var name = new StringBuilder(32);
                GetClassNameW(child, name, name.Capacity);
                if (name.ToString() != "Edit") return true;
                GetWindowThreadProcessId(child, out int pid);
                if (pid != process.Id) return true;
                for (var item = child; item != 0 && item != picker; item = GetParent(item))
                {
                    if (GetDlgCtrlID(item) is not (FileNameEdit or FileNameCombo)) continue;
                    edit = child;
                    return false;
                }
                return true;
            }, 0);
            const uint SetText = 0x0c;
            if (edit == 0 || SendMessageTimeoutW(edit, SetText, 0, source, 2, 1500, out var ok) == 0 || ok == 0)
                throw new InvalidOperationException("Windows file name control");
            Post(process, picker, Command, 1);
            await WaitAsync(() => Find(process, "전송할 파일 선택") == 0, "choose generated file", ct);
            var saved = await done.Task.WaitAsync(TimeSpan.FromSeconds(6),ct);
            if (saved != Path.Combine(local.Settings.DownloadPath, filename) ||
                !(await File.ReadAllBytesAsync(saved, ct)).SequenceEqual(payload))
                throw new InvalidDataException("payload or target");
            Console.WriteLine("PASS main file picker sent Unicode path and actual multi-chunk QUIC data with matching bytes");
        }
        finally { await incoming.StopServerAsync(CancellationToken.None); }
    }

    [DllImport("user32")] private static extern bool EnumChildWindows(nint parent, Visitor visitor, nint state);
    [DllImport("user32")] private static extern int GetDlgCtrlID(nint hwnd);
    [DllImport("user32")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int GetClassNameW(nint hwnd,StringBuilder name,int size);
    [DllImport("user32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern nint SendMessageTimeoutW(nint hwnd,uint message,nuint w,string value,uint flags,uint ms,out nuint result);

    private static async Task CheckNativeSourceAsync(Process process, nint main, DeviceInfo native, LocalSettings local,
        ChatConnection channel, int seconds, CancellationToken ct)
    {
        using var service = new TransferService(local);
        using var clipboard = new SimplyShare.Core.Clipboard.Win32ClipboardService();
        var reverse = seconds > 0 && Environment.GetEnvironmentVariable("SS_TEST_DUPLEX") == "1" ? new MotionCheck(null, seconds) : null;
        var source = seconds == 0 ? new NativeInputChecks.SourceDesktop() : null;
        using var desktop = reverse != null ? new MovingDesktop(Environment.GetEnvironmentVariable("SS_TEST_PAN") == "1") : null;
        using var display = new DeviceSession(native, service, local, clipboard, Duxel.App.DuxelApp.RequestFrame,
            _ => { }, _ => { }, () => { }, _ => throw new InvalidOperationException("Unexpected control"),
            reverse == null ? null : () => reverse.SourceFrame(desktop!), source);
        display.AttachIncomingConnection(channel, isInitiator: true);
        display.DrainUiActions();
        await WaitAsync(() => display.Screen?.State is { Supported: true, ViewerSupported: true }, "sender ready", ct);
        var screen = display.Screen!;
        screen.ToggleRequest();
        await WaitAsync(() => IsWindowVisible(main), "incoming request", ct);
        await Task.Delay(300, ct);
        if (screen.State.Remote != null) throw new InvalidDataException("unapproved video");
        await ClickAsync(process, main, 320, 314, ct);
        await WaitAsync(() => screen.State.Remote != null, "accepted source", ct);
        Console.WriteLine("PASS Native AOT sender accepted from main, first real desktop frame via QUIC");
        if (seconds == 0)
        {
            await NativeInputChecks.RunAsync(process, main, display, channel, local.Settings, source!, ct);
            return;
        }
        nint viewer = 0;
        if (reverse != null)
        {
            await ClickAsync(process, main, 261, 314, ct);
            await WaitAsync(() => screen.State.Requested, "second direction request", ct);
            screen.Start(true);
            await WaitAsync(() => (viewer = Find(process, "QUIC test · 화면 보기")) != 0 && IsWindowVisible(viewer), "second viewer", ct);
            reverse.TrackPublishedPeer(process, viewer);
            if (screen.State is not { Sharing: true, Remote: not null }) throw new InvalidDataException("duplex start");
            Console.WriteLine("PASS simultaneous live desktop sharing over one QUIC connection");
        }
        MotionCheck.Run(display, null, channel, seconds, ct, reverse);
        await WaitAsync(() => screen.State.Remote == null, "sender stops on viewer close", ct);
        if (!channel.IsConnected) throw new InvalidDataException("viewer closed chat");
        Console.WriteLine("PASS Native AOT sender stopped sharing on viewer close without closing chat");
        if (reverse != null)
        {
            var sent = screen.SentBytes;
            // A chat window produces a real desktop change even when the clock has stopped.
            await ClickAsync(process, main, 261, 274, ct);
            nint chat = 0;
            await WaitAsync(() => (chat = Find(process, "QUIC test (")) != 0 && screen.SentBytes > sent, "reverse still streaming", ct);
            if (!screen.State.Sharing || !IsWindowVisible(viewer)) throw new InvalidDataException("second direction interrupted");
            Post(process, chat, Close);
            Post(process, viewer, Close);
            await WaitAsync(() => !screen.State.Sharing && Find(process, "QUIC test · 화면 보기") == 0, "second direction stop", ct);
            if (!channel.IsConnected) throw new InvalidDataException("duplex stop closed chat");
            Console.WriteLine("PASS closing one viewer left the reverse stream live until the second viewer closed");
        }
    }

    private static async Task CheckViewerInputAsync(Process process, nint main, nint viewer,
        ChatConnection channel, LocalSettings local, CancellationToken ct)
    {
        // Observe only the synthetic test sequence. This endpoint has no injector or global hook.
        int sequence = 0;
        bool enabled = false;
        void Preference(SharePreferences p) => Volatile.Write(ref enabled, p.InputSharingEnabled);
        void Receive(InputEvent packet)
        {
            int stage = Volatile.Read(ref sequence);
            if (stage == 0 && packet is { Kind: InputEventKind.ScreenDown, Arg3: 1, Arg1: >= 32500 and <= 33000 })
                Volatile.Write(ref sequence,1);
            if (stage == 1 && packet is { Kind: InputEventKind.ScreenUp, Arg3: 1 }) Volatile.Write(ref sequence,2);
            if (stage == 2 && packet is { Kind: InputEventKind.ScreenKeyDown, Arg1: 0x7e }) Volatile.Write(ref sequence,3);
            if (stage == 3 && packet is { Kind: InputEventKind.ScreenKeyUp, Arg1: 0x7e }) Volatile.Write(ref sequence,4);
            if (stage == 4 && packet.Kind == InputEventKind.ScreenLeave) Volatile.Write(ref sequence,5);
        }
        channel.SharePreferencesReceived += Preference;
        channel.InputEventReceived += Receive;
        try
        {
            if (GetForegroundWindow() != viewer) throw new InvalidOperationException("Test viewer must have focus");
            await ClickAsync(process, viewer, 520, 330, ct, 1040,660);
            if (Volatile.Read(ref sequence) != 0) throw new InvalidDataException("control before grant");
            await ClickAsync(process,main,146,360,ct);
            await WaitAsync(() => Volatile.Read(ref enabled), "native input permission",ct);
            await ClickAsync(process, viewer, 520, 330, ct, 1040,660);
            if (Volatile.Read(ref sequence) != 0) throw new InvalidDataException("control before dual grant");
            Console.WriteLine("PASS published viewer blocks clicks without both grants");
            var peer = local.Settings;
            await channel.SendSharePreferencesAsync(new() { InputSharingEnabled = true },
                peer.Nickname,peer.DeviceId,peer.TransferPort,ct);
            await Task.Delay(200,ct);
            await ClickAsync(process, viewer, 520, 330, ct, 1040,660);
            await WaitAsync(() => Volatile.Read(ref sequence)==2, "native viewer left click over QUIC", ct);
            Post(process, viewer, 0x100, 0x7e);
            Post(process, viewer, 0x101, 0x7e);
            Post(process, viewer, 0x100, 0x1b);
            Post(process, viewer, 0x101, 0x1b);
            await WaitAsync(() => Volatile.Read(ref sequence) == 5, "native viewer F15 and Esc", ct);
            Console.WriteLine("PASS published viewer correctly forwards test click, key down/up, Escape release to local QUIC sink");
            await ClickAsync(process,main,146,360,ct);
            await WaitAsync(() => !Volatile.Read(ref enabled), "native input permission cleared",ct);
        }
        finally
        {
            channel.InputEventReceived -= Receive;
            channel.SharePreferencesReceived -= Preference;
        }
    }

    [DllImport("user32")] private static extern nint GetForegroundWindow();
    private delegate bool Visitor(nint window,nint state);
    [DllImport("user32")] private static extern bool EnumWindows(Visitor visitor,nint state);
    [DllImport("user32")] private static extern int GetWindowThreadProcessId(nint window,out int pid);
    [DllImport("user32",CharSet=CharSet.Unicode,ExactSpelling=true)] private static extern int GetWindowTextW(nint hwnd,StringBuilder name,int size);
    [DllImport("user32")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32",ExactSpelling=true)] private static extern bool PostMessageW(nint hwnd,uint message,nuint wParam,nint lParam);
}
