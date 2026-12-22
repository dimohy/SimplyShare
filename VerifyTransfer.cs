#!/usr/bin/env dotnet
#:property TargetFramework=net11.0-windows7.0
#:property LangVersion=14
#:property RuntimeIdentifier=win-x64
#:property SelfContained=true
#:property AssemblyName=SimplyShareVerification
#:project src/SimplyShare/SimplyShare.csproj
#:include MotionCheck.cs
#:include FeatureChecks.cs
#:include WindowsChecks.cs
#:include UpdateChecks.cs
#:include NativeChecks.cs
#:include NativeInputChecks.cs
using Duxel.App;
using Duxel.Core;
using Duxel.Windows.App;
using SimplyShare.Core.Clipboard;
using SimplyShare.Core.Discovery;
using SimplyShare.Models;
using SimplyShare.AppHost;
using SimplyShare.Services;
using SimplyShare.Core;
using SimplyShare.Core.Transfer;
using System.Net;
using System.Net.Sockets;

if (args is ["--observe-motion", var owner, var handle, ..] && args.Length is 3 or 4)
{
    MotionCheck.Observe(int.Parse(owner), nint.Parse(handle), args.Length == 4 ? int.Parse(args[3]) : null);
    return;
}
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(args.Contains("--motion") || args.Contains("--native-source") || args.Contains("--update-native") ? 150 : 70));
var ct = timeout.Token;
if (args is ["--recover-test", var recoveryTarget])
{
    var folder = new DirectoryInfo(Path.GetFullPath(recoveryTarget));
    string marker = Path.Combine(folder.FullName, "사용자 파일.txt");
    if (folder.Name != "업데이트 설치 시험" || !folder.FullName.StartsWith(Path.GetFullPath("artifacts/active/") , StringComparison.OrdinalIgnoreCase)
        || await File.ReadAllTextAsync(marker,ct) != "unchanged" || System.Diagnostics.Process.GetProcessesByName("SimplyShare").Length != 0)
        throw new InvalidOperationException("Only a dedicated, stopped test install can be recovered");
    var job = folder.EnumerateDirectories(".SimplyShare-update-*").Single().FullName;
    var before = UpdateBundle.Verify(Path.Combine(job, "previous"));
    await AutoUpdater.RestorePreviousAsync(job, UpdateBundle.Components);
    Check(UpdateBundle.Verify(folder.FullName).SignedData.SequenceEqual(before.SignedData) && await File.ReadAllTextAsync(marker,ct) == "unchanged",
        "restored all files and verified the original signature after interrupted native rollback");
    AutoUpdater.Discard(job, finished:true);
    Check(!Directory.Exists(job), "only the verified, superseded test stage was cleared");
    return;
}
if (args is ["--update" or "--update-native", var baseline, var candidate, var run])
{
    var evidence = new DirectoryInfo(Path.GetFullPath(run));
    if (!evidence.Exists || evidence.EnumerateFileSystemInfos().Any()) throw new InvalidOperationException("Expected empty test folder");
    await UpdateChecks.RunAsync(baseline,candidate,evidence,args[0] == "--update-native",ct);
    return;
}
// Don't report a successful smoke test for a misspelt or incomplete interactive test.
bool valid = args switch
{
    ["--native" or "--native-input", var exe] => File.Exists(exe),
    ["--native-motion" or "--native-source", var exe, var seconds] =>
        File.Exists(exe) && int.TryParse(seconds, out var duration) && duration is >= 3 and <= 45,
    ["--motion", var seconds] => int.TryParse(seconds, out var duration) && duration is >= 2 and <= 120,
    ["--ui", var name, _, ..] when args.Length is 3 or 4 =>
        name is "main" or "devices" or "small" or "settings" or "setup" or "transfer" or "receive-text" or
            "multi-files" or "viewer" or "quick" or "quick-confirm" or "update" or "update-busy" or "active" or
            "request" or "unread" or "screen" or "control" or "chat" or "empty" or "multi" or "wrap" or "conversation",
    _ => args.All(a => a is "--features" or "--large" or "--stall" or "--profile-video" or "--video" or "--dxgi" or "--capture")
        && (!args.Contains("--stall") || args.Contains("--features"))
};
if (!valid)
{
    Console.Error.WriteLine("Invalid SimplyShare verification arguments. See docs/verification-v1.1.md.");
    Environment.ExitCode = 2;
    return;
}
using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
probe.Close();
var root = Directory.CreateTempSubdirectory("SimplyShareCheck-");
try
{
    Check(NativeFileDialog.ParseSelection("C:\\자료\\문서.txt\0\0").Single() == @"C:\자료\문서.txt" &&
        NativeFileDialog.ParseSelection("C:\\자료\0가.txt\0나.png\0\0").SequenceEqual([@"C:\자료\가.txt", @"C:\자료\나.png"]) &&
        NativeFileDialog.ParseSelection("\0\0").Count == 0, "file picker single, multiple and cancel");
    var receiver = new LocalSettings("받는 쪽", port, Path.Combine(root.FullName, "in"));
    receiver.Settings.NetworkRanges = ["127.0.0.1"];
    using var server = new TransferService(receiver);
    using var client = new TransferService(new LocalSettings("보내는 쪽", port + 1, root.FullName));
    var invite = PeerInvite.Create(receiver.Settings, "127.0.0.1");
    var target = PeerInvite.Parse(invite, new AppSettings()) ?? throw new InvalidDataException();
    Check(PeerInvite.Parse(invite, receiver.Settings) == null && PeerInvite.Parse("SS2-invalid", new()) == null &&
        PeerInvite.Parse(invite, new() { NetworkRanges = ["10.*.*.*"] }) == null, "invite self, format and network filter");
    var text = new TaskCompletionSource<string>();
    var files = new TaskCompletionSource<IReadOnlyList<string>>();
    var incoming = new TaskCompletionSource<ChatConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.TransferRequested += request => Task.FromResult(request.TextContent != "reject");
    server.TextReceived += (_, _, value) => text.TrySetResult(value);
    server.FilesReceived += (_, _, paths) => files.TrySetResult(paths);
    server.ChatEstablished += connection => incoming.TrySetResult(connection);
    await server.StartServerAsync(ct);
    try
    {
        await client.SendTextAsync(target with { CertificateHash = new string('0', 64) }, "invalid pin", ct);
        throw new Exception("Wrong certificate accepted");
    }
    catch (System.Security.Authentication.AuthenticationException)
    {
        Console.WriteLine("PASS mismatched certificate rejected");
    }
    await client.SendTextAsync(target, "안녕하세요 👋", ct);
    Check(await text.Task.WaitAsync(ct) == "안녕하세요 👋", "UTF-8 text");
    try
    {
        await client.SendTextAsync(target, "reject", ct);
        throw new Exception("Rejected message accepted");
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Console.WriteLine("PASS rejection"); }
    var source = Directory.CreateDirectory(Path.Combine(root.FullName, "자료"));
    var nested = source.CreateSubdirectory("하위");
    source.CreateSubdirectory("빈 폴더");
    var large = new byte[8 * 1024 * 1024 + 17];
    Random.Shared.NextBytes(large);
    File.WriteAllBytes(Path.Combine(nested.FullName, "large.bin"), large);
    File.WriteAllText(Path.Combine(source.FullName, "작은.txt"), "내용");
    File.WriteAllBytes(Path.Combine(source.FullName, "empty"), []);
    await client.SendFilesAsync(target, [source.FullName], ct);
    var paths = await files.Task.WaitAsync(ct);
    Check(paths.Count == 3 && paths.All(p => File.ReadAllBytes(p).SequenceEqual(File.ReadAllBytes(
        Path.Combine(root.FullName, Path.GetRelativePath(receiver.Settings.DownloadPath, p))))), "folder + empty, small, multi-chunk files");
    Check(Directory.Exists(Path.Combine(receiver.Settings.DownloadPath, "자료", "빈 폴더")), "empty directory");
    files = new();
    var first = Path.Combine(root.FullName, "first");
    var second = Path.Combine(root.FullName, "second");
    Directory.CreateDirectory(first);
    Directory.CreateDirectory(second);
    File.WriteAllText(Path.Combine(first, "same.txt"), "first");
    File.WriteAllText(Path.Combine(second, "same.txt"), "second");
    await client.SendFilesAsync(target, [Path.Combine(first, "same.txt"), Path.Combine(second, "same.txt")], ct);
    Check((await files.Task.WaitAsync(ct)).Select(File.ReadAllText).SequenceEqual(["first", "second"]), "duplicate names preserve both sources");
    using var a = await client.ConnectChatAsync(target, ct);
    using var b = await incoming.Task.WaitAsync(ct);
    var reply = new TaskCompletionSource<string>();
    var clipboard = new TaskCompletionSource<string>();
    a.TextReceived += (_, _, value) => reply.TrySetResult(value);
    b.ClipboardTextReceived += (_, _, value) => clipboard.TrySetResult(value);
    a.StartReceiveLoop();
    b.StartReceiveLoop();
    await Task.WhenAll(a.SendClipboardTextAsync("복사", "A", "a", port, ct), b.SendTextAsync("답장", "B", "b", port, ct));
    Check(await reply.Task.WaitAsync(ct) == "답장" && await clipboard.Task.WaitAsync(ct) == "복사", "duplex chat + clipboard transport");
    var input = new TaskCompletionSource<InputEvent>();
    b.InputEventReceived += ev => input.TrySetResult(ev);
    var move = new InputEvent { Kind = InputEventKind.MouseMove, Arg1 = 5, Arg2 = -1 };
    await a.SendInputEventAsync(move, "A", "a", port, ct);
    Check(await input.Task.WaitAsync(ct) == move, "input packet without injecting OS input");
    int captures = 0;
    int nextValue = 41;
    ScreenFrame Sample(byte value)
    {
        Interlocked.Increment(ref captures);
        var pixels = new byte[640 * 360 * 4];
        Array.Fill(pixels, value);
        return new(640, 360, pixels);
    }
    async Task UntilAsync(Func<bool> ok)
    {
        while (!ok()) await Task.Delay(15, ct);
    }

    using var left = new ScreenSession(a, () => { }, () => Sample((byte)Volatile.Read(ref nextValue)));
    int cursor = 0;
    using var right = new ScreenSession(b, () => { }, () => Sample(79), pointer: () =>
        Volatile.Read(ref cursor) == 1 ? new ScreenPointer(32768, 65535) : null);
    await UntilAsync(() => left.State.Supported && right.State.Supported);
    left.ToggleRequest();
    await UntilAsync(() => right.State.Requested);
    right.Decline();
    await UntilAsync(() => !left.State.Waiting);
    left.ToggleRequest();
    await UntilAsync(() => right.State.Requested);
    left.ToggleRequest();
    await UntilAsync(() => !right.State.Requested);
    right.Start(true);
    Check(!right.State.Sharing && captures == 0, "no capture on request, refusal, cancellation or stale approval");
    left.ToggleRequest();
    await UntilAsync(() => right.State.Requested);
    right.Start(true);
    await UntilAsync(() => left.State.Remote != null);
    left.Start(false);
    await UntilAsync(() => right.State.Remote != null);
    Check(left.State.Remote!.Pixels.All(p => p == 79) && right.State.Remote!.Pixels.All(p => p == 41), "simultaneous direct + approved sharing");
    Volatile.Write(ref nextValue, 109);
    await UntilAsync(() => right.State.Remote?.Pixels[0] == 109);
    Check(right.State.Remote!.Pixels.All(p => p == 109), "changed screen replaces previous frame");
    Volatile.Write(ref cursor,1);
    await UntilAsync(() => left.State.Pointer is { X: 32768, Y: 65535 });
    Volatile.Write(ref cursor,0);
    await UntilAsync(() => left.State.Pointer == null);
    Check(true,"pointer follows host on a static frame, hides outside primary");
    left.EndViewing();
    await UntilAsync(() => left.State.Remote == null && !right.State.Sharing);
    Check(left.State.Sharing && right.State.Remote != null, "viewer can stop incoming stream independently");
    var continuing = new TaskCompletionSource<string>();
    b.TextReceived += (_, _, value) => continuing.TrySetResult(value);
    await a.SendTextAsync("계속", "A", "a", port, ct);
    Check(await continuing.Task.WaitAsync(ct) == "계속", "chat during sharing");
    right.Start(false);
    await UntilAsync(() => left.State.Remote != null);
    var leaving = new TaskCompletionSource();
    a.ChatCloseRequested += () => leaving.TrySetResult();
    await b.SendChatCloseRequestAsync("B", "b", port, ct);
    await leaving.Task.WaitAsync(ct);
    Console.WriteLine("PASS chat exit delivered");
    b.Dispose();
    // The two QUIC receive loops finish independently on separate workers.
    await UntilAsync(() => !left.State.Supported && !right.State.Supported).WaitAsync(TimeSpan.FromSeconds(3), ct);
    Check(!left.State.Sharing && !right.State.Sharing && left.State.Remote == null && right.State.Remote == null,
        "disconnect clears both sessions");
    var corrupt = Sample(13).Encode();
    try
    {
        ScreenFrame.Decode(corrupt.AsSpan(0, corrupt.Length / 2));
        throw new Exception("Truncated image accepted");
    }
    catch (InvalidDataException) { Console.WriteLine("PASS truncated screen rejected"); }
    if (args.Contains("--features") || args.Contains("--large"))
        await FeatureChecks.FilesAsync(target,receiver,server,client,root,args.Contains("--large"),ct);
    if (args.Contains("--features"))
    {
        FeatureChecks.Frames();
        await FeatureChecks.IncompleteFileAsync(root,args.Contains("--stall"),ct);
        await FeatureChecks.InfrastructureAsync(root.FullName, ct);
        await FeatureChecks.QuickAsync(target,receiver,server,client,root,ct);
        incoming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await FeatureChecks.SessionsAsync(target, receiver, server, client, incoming.Task, ct);
    }
    if (args.Contains("--profile-video")) MotionCheck.ProfileVideo(ct);
    if (args.Contains("--video"))
    {
        const int w = 1280, h = 536;
        using var encoder = new MediaTransform(true, w, h);
        using var decoder = new MediaTransform(false, w, h);
        var nv12 = new byte[w * h * 3 / 2];
        Array.Fill(nv12, (byte)128);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int count = 0;
        for (int i = 0; i < 30; i++)
        {
            Array.Fill(nv12, (byte)(30 + i * 6), 0, w*h);
            var compressed = encoder.Convert(nv12, ct);
            if (i == 0) Console.WriteLine($"video first packet={compressed.Length}");
            var decoded = decoder.Convert(compressed, ct);
            if (decoded.Length >= nv12.Length && Math.Abs(decoded[32]-nv12[32]) < 5) count++;
        }
        Check(count == 30, $"H264 {count} frames in {timer.ElapsedMilliseconds}ms");
        FeatureChecks.VideoColors(encoder, decoder, ct);
    }
    if (args.Contains("--dxgi"))
    {
        using var capture = new DesktopDuplication();
        ScreenFrame? frame = null;
        while (frame == null) { ct.ThrowIfCancellationRequested(); frame = capture.Next(null); }
        Check(frame.Pixels.AsSpan().IndexOfAnyExcept((byte)0, (byte)255) >= 0, $"DXGI {frame.Width}x{frame.Height}");
    }
    if (args.Contains("--capture"))
    {
        var desktop = DesktopCapture.Capture();
        var roundtrip = ScreenFrame.Decode(desktop.Encode());
        Check(desktop.Pixels.SequenceEqual(roundtrip.Pixels), $"local desktop {desktop.Width}x{desktop.Height} in memory");
    }
    if (args is ["--motion", var duration])
    {
        incoming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var origin = await client.ConnectChatAsync(target, ct);
        using var viewer = await incoming.Task.WaitAsync(ct);
        if (!IPAddress.IsLoopback(IPAddress.Parse(target.IpAddress))) throw new InvalidOperationException();
        using var clipboardService = new Win32ClipboardService();
        using var state = new DeviceSession(target, client, receiver, clipboardService,
            DuxelApp.RequestFrame, _ => { }, _ => { }, () => { });
        state.AttachIncomingConnection(viewer, false);
        state.DrainUiActions();
        using var pan = Environment.GetEnvironmentVariable("SS_TEST_PAN") == "1" ? new MovingDesktop() : null;
        using var sender = new ScreenSession(origin, () => { }, pan == null ? null : pan.Next);
        origin.StartReceiveLoop();
        await UntilAsync(() => state.Screen!.State.Supported && sender.State.Supported);
        MotionCheck.Run(state, sender, viewer, int.Parse(duration), ct);
        sender.Stop();
        await UntilAsync(() => !sender.State.Sharing && state.Screen!.State.Remote == null);
        Check(!state.Screen!.State.Sharing, "motion stopped, receiver cleared");
    }
    if (args is ["--ui", var view, var png, ..] && args.Length is 3 or 4)
    {
        if (File.Exists(png)) throw new IOException("Choose a new PNG path.");
        ScreenFrame? surface = null;
        if (args.Length == 4)
        {
            if (view is not ("screen" or "control")) throw new ArgumentException("Only the viewer takes a sample frame.");
            var sample = Duxel.Platform.Windows.WindowsUiImageDecoder.Shared.Decode(args[3]);
            if (sample.Width is < 620 or > ScreenFrame.MaxWidth || sample.Height is < 320 or > ScreenFrame.MaxHeight)
                throw new ArgumentException("Choose a public example frame between 620x320 and 1280x800.");
            surface = new(sample.Width, sample.Height, sample.RgbaPixels);
        }
        int testClick = 0;
        bool fitted = surface is { Width: 1131, Height: 684 } && Environment.GetEnvironmentVariable("SS_TEST_FIT") == "1";
        (int X, int Y) receivedPoint = default;
        SimplyShareTheme.IsDark = Environment.GetEnvironmentVariable("SS_TEST_DARK") == "1";
        var capture = new DuxelFrameCapture();
        using var clipboardService = new Win32ClipboardService();
        using var discovery = new DiscoveryService(receiver);
        var controller = new SimplyShareController(receiver, discovery, server, clipboardService, _ => "192.168.0.10");
        receiver.Settings.IsSetupCompleted = true;
        bool longNames = Environment.GetEnvironmentVariable("SS_TEST_LONG_NAMES") == "1";
        receiver.Settings.Nickname = longNames ? "회의실 모니터와 연결한 발표용 데스크톱 컴퓨터 · 2026년 겨울" : "내 PC";
        var remote = target with { Nickname = longNames ? "서재 무선 노트북을 사용해 사진을 편집하는 기기 (두 번째 디스플레이)" : "서재 노트북", IpAddress = "192.168.0.11" };
        UiScreen screen;
        controller.HandleDevicesChanged(view == "main" ? [] : [remote,
            target with { DeviceId = "desktop", Nickname = "작업실 PC", IpAddress = "192.168.0.12" }]);
        controller.DrainUiActions();
        int width, height;
        if (view is "transfer" or "receive-text" or "multi-files")
            (screen, width, height) = (new SimplyShareTransferRequestScreen(new TransferRequest
            {
                Type = view == "receive-text" ? TransferType.Text : view == "multi-files" ? TransferType.Files : TransferType.File,
                SenderNickname = "서재 노트북", SenderDeviceId = "device01", TextContent = "오늘 회의에서 사용할 자료입니다.\n참고해 주세요.",
                TotalSize = 2048, Files = view != "multi-files" ? [new() { RelativePath = "회의 자료.pdf", Size = 2048 }]
                    : [new() { RelativePath = "지난해 업무 및 프로젝트 성과 보고 자료/프로젝트 진행 현황과 다음 회의 계획.xlsx", Size = 2048 }, new() { RelativePath="안내.txt",Size=0 }]
            }, (_,_) => { }), 390, 230);
        else if (view == "viewer")
            (screen, width, height) = (new SimplyShareTextViewerScreen("한글 메시지와 English text", () => { }), 500, 400);
        else if (view == "main") (screen, width, height) = (new SimplyShareScreen(controller), 360, 520);
        else if (view == "settings") (screen, width, height) = (new SimplyShareSettingsScreen(new(), _ => null), 420, 450);
        else if (view == "setup") (screen, width, height) = (new SimplyShareSetupScreen(new(), () => null, () => { }), 400, 350);
        else
        {
            incoming = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var outgoing = await client.ConnectChatAsync(target, ct);
            var peer = await incoming.Task.WaitAsync(ct);
            controller.AttachPeer(remote, outgoing, isInitiator: true);
            controller.DrainUiActions();
            var state = controller.SelectedSession!;
            state.InputText = "네, 잘 보입니다.";
            int updates = 0;
            var session = new ScreenSession(peer, DuxelApp.RequestFrame, () =>
            {
                if (surface is not null) return surface;
                var image = Sample(255);
                var blue = (byte)(255 - Interlocked.Increment(ref updates) % 12);
                for (int i = 0; i < image.Pixels.Length; i += 4)
                {
                    image.Pixels[i] = (byte)(i / 4 % image.Width / 3);
                    image.Pixels[i+2] = blue;
                    image.Pixels[i+1] = (byte)(i / 4 / image.Width / 2);
                }
                return image;
            });
            peer.StartReceiveLoop();
            await UntilAsync(() => session.State.Supported);
            if (view is "screen" or "active" or "control" or "update-busy") session.Start(false);
            if (view is "quick" or "quick-confirm")
            {
                controller.Quick.Toggle();
                if (view == "quick-confirm")
                    controller.Quick.Prepare(controller.Devices, remote, ["팀 프로젝트 진행 현황과 다음 회의에서 검토할 자료.xlsx"]);
            }
            if (view is "update" or "update-busy") controller.NotifyUpdateReady("preview-only","1.1.1");
            if (view == "request") session.ToggleRequest();
            if (view is "chat" or "unread") await peer.SendTextAsync("이제 화면이 보이나요?", "상대", "peer01", port, ct);
            await Task.Delay(250, ct);
            controller.DrainUiActions();
            Check(!controller.ChatIsOpen(remote.DeviceId), "peer connection without opening chat");
            if (view == "control")
            {
                // Record the viewer's click over QUIC. This peer never injects input.
                peer.InputEventReceived += packet =>
                {
                    if (packet.Kind == InputEventKind.ScreenDown)
                    {
                        receivedPoint = (packet.Arg1, packet.Arg2);
                        Interlocked.CompareExchange(ref testClick, 1, 0);
                    }
                    if (packet.Kind == InputEventKind.ScreenUp) Interlocked.CompareExchange(ref testClick, 2, 1);
                };
                state.SetInputSharingEnabled(true);
                await peer.SendSharePreferencesAsync(new SharePreferences { InputSharingEnabled = true }, "상대", "peer01", port,ct);
                await UntilAsync(() => state.CanControlScreen);
            }
            if (view is "screen" or "control")
            {
                await UntilAsync(() => state.Screen!.State.Remote != null);
                if (surface != null)
                    Check(state.Screen!.State.Remote!.Pixels.AsSpan().SequenceEqual(surface.Pixels), "unaltered example pixels through QUIC");
                (screen, width, height) = (new ScreenPanel(state), surface?.Width ?? 928, (surface?.Height ?? 524) + ScreenPanel.ToolbarHeight);
                if (fitted) (width, height) = (1040, 660);
            }
            else if (view is "chat" or "empty" or "multi" or "wrap" or "conversation")
            {
                if (view == "conversation")
                {
                    // Fixed example data keeps documentation reproducible and private.
                    var start = new DateTime(2026, 12, 22, 17, 8, 0);
                    state.Messages.AddRange([
                        new() { Type = ChatMessageType.Text, Direction = ChatDirection.Received,
                            Text = "풍차가 있는 화면, 지금 보여요?", Timestamp = start },
                        new() { Type = ChatMessageType.Text, Direction = ChatDirection.Sent,
                            Text = "네. 노을로 바꿔 볼게요.", Timestamp = start.AddMinutes(1) },
                        new() { Type = ChatMessageType.Text, Direction = ChatDirection.Received,
                            Text = "이게 좋네요. 이미지도 보내 주세요.", Timestamp = start.AddMinutes(1) },
                        new() { Type = ChatMessageType.File, Direction = ChatDirection.Sent,
                            FileName = "풍차 언덕.png", FileSize = 76536, Timestamp = start.AddMinutes(2) },
                        new() { Type = ChatMessageType.Text, Direction = ChatDirection.Received,
                            Text = "잘 받았습니다!", Timestamp = start.AddMinutes(3) }
                    ]);
                    state.InputText = "한낮 풍경도 보내 드릴게요.";
                }
                if (view == "empty") state.InputText = "";
                if (view == "wrap") state.InputText = "자동 줄바꿈이 되어도 첫 글자와 마지막 글자, 커서가 모두 잘 보이는지 확인하기 위한 문장입니다.";
                if (view == "multi") state.InputText = "첫 번째 줄\n두 번째 줄\n마지막 글자 확인";
                (screen, width, height) = (new SimplyShareChatScreen(state, _ => { }), 450, view == "conversation" ? 480 : 600);
            }
            else if (view == "small") (screen, width, height) = (new SimplyShareScreen(controller), 340, 480);
            else (screen, width, height) = (new SimplyShareScreen(controller), 360, 520);
        }
        DuxelWindowsApp.Run(new DuxelAppOptions
        {
            Design = SimplyShareTheme.Design,
            Window = new() { Title = "SimplyShare UI verification", Width = width, Height = height, WindowCreated = MotionCheck.PreviewWindow },
            Renderer = screen is ScreenPanel ? SimplyShareTheme.ViewerRenderer : SimplyShareTheme.CompactRenderer,
            Font = SimplyShareTheme.CompactFont,
            Frame = new() { Capture = capture, LineHeightScale = 1.2f },
            Screen = new Snapshot(screen, capture, png, view == "toggle" ? controller.ToggleTheme : null,
                view == "control" ? () =>
                {
                    var input = ((ScreenPanel)screen).Input;
                    nint point = fitted ? 427 | (607 << 16) : width / 2 | ((height / 2) << 16);
                    if (!input.Handle(0x201, 1, point) || !input.Handle(0x202, 0, point) || !input.Active)
                        throw new InvalidOperationException("Viewer control did not start");
                } : null, surface)
        });
        if (view == "control")
        {
            await UntilAsync(() => Volatile.Read(ref testClick) == 2);
            Check(((ScreenPanel)screen).Input.Active, "captured active viewer after a real session click");
            if (fitted) Check(receivedPoint == (26822, 59976), "fitted viewer (427,607) delivers (26822,59976) via QUIC");
        }
        if (screen is IDisposable disposable) disposable.Dispose();
        Check(File.Exists(png), view);
    }
    if (args is ["--native", var path]) await NativeChecks.RunAsync(path, root, ct);
    if (args is ["--native-input", var inputApp])
        await NativeChecks.RunAsync(inputApp, root, ct, nativeSource: true);
    if (args is ["--native-motion" or "--native-source", var app, var nativeDuration] &&
        int.TryParse(nativeDuration, out int length) && length is >= 3 and <= 45)
        await NativeChecks.RunAsync(app, root, ct, length, nativeSource: args[0] == "--native-source");
    await server.StopServerAsync(ct);
}
finally { root.Delete(true); }

static void Check(bool ok, string name)
{
    if (!ok) throw new InvalidDataException(name);
    Console.WriteLine($"PASS {name}");
}

sealed class LocalSettings(string name, int port, string path) : ISettingsService
{
    public AppSettings Settings { get; } = new() { Nickname = name, TransferPort = port, DownloadPath = path };
    public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}


sealed class Snapshot(UiScreen screen, DuxelFrameCapture capture, string path, Action? toggle = null, Action? interact = null,
    ScreenFrame? expected = null) : UiScreen
{
    private int _frames;
    public override void Render(UiImmediateContext ui)
    {
        if (_frames == 4) toggle?.Invoke();
        if (_frames == 6) interact?.Invoke();
        screen.Render(ui);
        if (++_frames == 15)
            capture.Request(image =>
            {
                DuxelFrameCapture.SavePng(path, image);
                if (toggle != null)
                {
                    int input = image.RgbaPixels[4 * ((image.Height - 56) * image.Width + 215) + 1];
                    if ((input < 128) != SimplyShareTheme.IsDark) throw new InvalidDataException($"input palette {input}");
                    Console.WriteLine($"PASS live Fluent theme switch G={input}");
                }
                if (screen is SimplyShareScreen) CheckToolbar(image);
                if (expected != null) CheckSurface(image, expected);
                DuxelApp.Exit();
            });
        DuxelApp.RequestFrame();
    }

    private static void CheckSurface(UiImageData image, ScreenFrame source)
    {
        // At native size, color display must not apply the UI glyph transfer
        // curve. The two-pixel control border intentionally covers the edges.
        const int margin = 2;
        if (image is { Width: 1040, Height: 660 } && source is { Width: 1131, Height: 684 })
        {
            var bounds = ScreenInput.Fit(new(0, ScreenPanel.ToolbarHeight, 1040, 660 - ScreenPanel.ToolbarHeight),
                source.Width, source.Height);
            if (bounds is not { X: 12, Y: 46, Width: 1015, Height: 614 })
                throw new InvalidDataException("Unexpected image placement in the fitted viewer");
            // Check the two gutters all the way down. Sample the page background
            // inside the viewport, clear of the scrollbar and the control outline.
            for (int y = 48; y < 658; y++)
            {
                int Green(int x) => image.RgbaPixels[4 * (y * image.Width + x) + 1];
                if (Green(8) != 27 || Green(16) < 210 || Green(1006) < 210 || Green(1030) != 27)
                    throw new InvalidDataException($"Viewer side margins at y={y}");
            }
            Console.WriteLine("PASS example pixels fit 1015x614 at (12,46) with side margins");
            return;
        }
        if (image.Width != source.Width || image.Height != source.Height + ScreenPanel.ToolbarHeight)
            throw new InvalidDataException("Unexpected viewer scaling");
        int checkedPixels = 0;
        for (int y = margin; y < source.Height - margin; y++)
        for (int x = margin; x < source.Width - margin; x++)
        {
            int offset = 4 * (y * source.Width + x);
            int rendered = offset + 4 * ScreenPanel.ToolbarHeight * source.Width;
            if (!source.Pixels.AsSpan(offset, 3).SequenceEqual(image.RgbaPixels.AsSpan(rendered, 3)))
                throw new InvalidDataException($"Viewer RGB mismatch at ({x}, {y})");
            checkedPixels++;
        }
        Console.WriteLine($"PASS {checkedPixels} example pixels match rendered RGB");
    }

    private static void CheckToolbar(UiImageData image)
    {
        // Compare actual ink bounds and weighted centers in both palettes.
        (double Center, double Mean) Measure(int cx)
        {
            int first = 64, last = 0;
            double sum = 0, weight = 0;
            var bg = image.RgbaPixels[4 * (20 * image.Width + cx - 14) + 1];
            for (int y = 18; y < 46; y++)
            for (int x = cx - 13; x <= cx + 13; x++)
            {
                int coverage = Math.Abs(image.RgbaPixels[4 * (y * image.Width + x) + 1] - bg);
                if (coverage <= 48) continue;
                first = Math.Min(first, y);
                last = Math.Max(last, y);
                sum += coverage * (y + .5);
                weight += coverage;
            }
            if (weight == 0 || last - first < 13) throw new InvalidDataException("Missing toolbar glyph");
            return ((first + last + 1) * .5, sum / weight);
        }
        var theme = Measure(image.Width - 65);
        var settings = Measure(image.Width - 29);
        Console.WriteLine($"toolbar centers={theme.Center:F1},{settings.Center:F1} weighted={theme.Mean:F2},{settings.Mean:F2}");
        if (Math.Abs(theme.Center - settings.Center) > .5 || Math.Abs(theme.Mean - settings.Mean) > 1 ||
            Math.Abs(theme.Center - 32) > .5 || Math.Abs(settings.Center - 32) > .5)
            throw new InvalidDataException("Misaligned theme / settings icons");
    }
}
