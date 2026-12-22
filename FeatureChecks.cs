using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SimplyShare.AppHost;
using SimplyShare.Core;
using SimplyShare.Core.Discovery;
using SimplyShare.Core.Input;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;
using SimplyShare.Services;

internal static class FeatureChecks
{
    private static void Check(bool pass, string test)
    {
        if (!pass) throw new InvalidDataException(test);
        Console.WriteLine($"PASS {test}");
    }

    internal static int FreePort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    internal static async Task InfrastructureAsync(string root, CancellationToken ct)
    {
        WindowsChecks.Run();
        CheckBoundaryInput();
        var folder = Path.Combine(root,"local-settings");
        var changes = new List<bool>();
        var settings = new SettingsService(folder, changes.Add);
        var data = settings.Settings;
        data.Nickname = "검증 PC";
        data.DarkMode = true;
        data.IsSetupCompleted = true;
        data.NetworkRanges = ["127.0.0.1"];
        data.PairedDeviceIds = ["device01"];
        data.DownloadPath = Path.Combine(folder,"받은 파일");
        data.TransferPort = FreePort();
        do data.DiscoveryPort = FreePort(); while (data.DiscoveryPort == data.TransferPort);
        data.RunAtStartup = true;
        await Task.WhenAll(Enumerable.Range(0,8).Select(_ => settings.SaveAsync(ct)));
        var loaded = new SettingsService(folder, changes.Add);
        await loaded.LoadAsync(ct);
        Check(loaded.Settings.Nickname == data.Nickname && loaded.Settings.DeviceId == data.DeviceId &&
            loaded.Settings.DarkMode == true && loaded.Settings.IsSetupCompleted && loaded.Settings.PairedDeviceIds.Single() == "device01" &&
            changes.Count == 8 && changes.All(x => x) && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
            "8 serialized saves, JSON roundtrip and startup setting via isolated callback");
        using var discovery = new DiscoveryService(loaded);
        using var transfers = new TransferService(loaded);
        var clipboard = new TestClipboard();
        var controller = new SimplyShareController(loaded,discovery,transfers,clipboard,_ => "127.0.0.1");
        await controller.InitializeAsync(ct);
        try
        {
            controller.CopyInvite();
            var invite = PeerInvite.Parse(clipboard.CurrentText!,new AppSettings());
            Check(invite?.DeviceId == data.DeviceId && invite.Port == data.TransferPort && invite.CertificateHash == QuicTransport.Fingerprint,
                "main invitation copy and parse");
            var draft = controller.SettingsDraft;
            draft.DiscoveryPort = data.TransferPort;
            Check(controller.TrySaveSettingsDialog(draft) != null && loaded.Settings.DiscoveryPort == data.DiscoveryPort,
                "duplicate UDP ports rejected");
            draft.DiscoveryPort = data.DiscoveryPort;
            draft.NetworkRangesText = "256.1.1.*";
            Check(controller.TrySaveSettingsDialog(draft) != null && loaded.Settings.NetworkRanges.Single()=="127.0.0.1",
                "incorrect network range rejected");
            draft.NetworkRangesText = "127.0.0.1";
            draft.Nickname = "첫 줄\n두 번째 줄";
            Check(controller.TrySaveSettingsDialog(draft) != null && loaded.Settings.Nickname == data.Nickname,
                "device names rejected when discovery cannot carry them");
            draft.Nickname = "수정한 PC";
            draft.RunAtStartup = false;
            Check(controller.TrySaveSettingsDialog(draft) == null && !changes.Last() && loaded.Settings.Nickname == "수정한 PC",
                "settings dialog save and startup disabled via callback");
            int previousPort = loaded.Settings.TransferPort;
            do draft.TransferPort = FreePort(); while (draft.TransferPort == previousPort || draft.TransferPort == data.DiscoveryPort);
            Check(controller.TrySaveSettingsDialog(draft) == null && loaded.Settings.AdvertisedPort == previousPort
                && loaded.Settings.TransferPort == draft.TransferPort, "saved port is not advertised until rebinding");
            draft.TransferPort = previousPort;
            Check(controller.TrySaveSettingsDialog(draft) == null, "port draft restored");
            var request = new TransferRequest{ SenderDeviceId="device01",SenderNickname="known",
                Type=TransferType.File,CertificateHash=QuicTransport.Fingerprint };
            Check(!controller.FileTransferApproved(request),"legacy ID alone cannot authorize a file");
            controller.GrantFilePermission(request);
            Check(controller.FileTransferApproved(request) && !controller.FileTransferApproved(request with { CertificateHash=new string('1',64) })
                && !controller.FileTransferApproved(request with { Type=TransferType.Text }), "file approval pinned to authenticated session, no clipboard grant");
            var udp = new IPEndPoint(IPAddress.Loopback, data.DiscoveryPort);
            using var peerSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
            var beacon = new DiscoveryMessage
            {
                Type = DiscoveryMessageType.Discovery, DeviceId = "peer987", Nickname = "example", Port = FreePort(),
                CertificateHash = QuicTransport.Fingerprint, Version = AppVersion.CurrentString
            };
            async Task Post(DiscoveryMessage message) => await peerSocket.SendAsync(
                JsonSerializer.SerializeToUtf8Bytes(message,AppJsonContext.Default.DiscoveryMessage),udp,ct);
            async Task Wait(Func<bool> ready)
            {
                var begin = Environment.TickCount64;
                while (!ready())
                {
                    if (Environment.TickCount64 - begin > 4000) throw new TimeoutException("UDP device state");
                    await Task.Delay(10, ct);
                    controller.DrainUiActions();
                }
                controller.DrainUiActions();
            }
            await Post(beacon with { DeviceId = data.DeviceId });
            await Post(beacon with { CertificateHash = "bad" });
            await Task.Delay(120,ct);
            Check(discovery.Devices.Count == 0, "own and invalid beacons ignored");
            await Post(beacon);
            await Wait(() => controller.Devices.Count == 1);
            controller.CopyInvite();
            var status = controller.StatusMessage;
            await Post(beacon with { Type = DiscoveryMessageType.Heartbeat, Nickname = "changed" });
            await Wait(() => controller.Devices[0].Nickname == "changed");
            Check(controller.StatusMessage == status, "a heartbeat preserves the user's last action status");
            await Post(beacon with { Type = DiscoveryMessageType.Goodbye, CertificateHash = new string('1',64) });
            await Task.Delay(80,ct);
            Check(discovery.Devices.Count == 1, "UDP discovery, heartbeat rename and mismatched goodbye ignored");
            await Post(beacon with { Type = DiscoveryMessageType.Goodbye });
            await Wait(() => controller.Devices.Count == 0);
            Check(true, "UDP goodbye removed device");
        }
        finally { await controller.ShutdownAsync(ct); }
        var failing = new SettingsService(folder, _ => throw new IOException("expected startup registration failure"));
        await failing.LoadAsync(ct);
        var rejected = new SimplyShareController(failing,discovery,transfers,clipboard,_ => "127.0.0.1");
        var invalid = new SettingsDraft { Nickname = "저장 실패", DownloadPath = data.DownloadPath,
            DiscoveryPort = data.DiscoveryPort, TransferPort = data.TransferPort, RunAtStartup = true };
        Check(rejected.TrySaveSettingsDialog(invalid) != null && failing.Settings.Nickname == "수정한 PC"
            && !failing.Settings.RunAtStartup, "failed settings save restores in-memory preferences");
        await failing.LoadAsync(ct);
        Check(failing.Settings.Nickname == "수정한 PC" && !Directory.EnumerateFiles(folder, "*.tmp").Any(),
            "failed settings save preserves the previous JSON and cleans the temporary file");
        using var restart = new TransferService(loaded);
        await restart.StartServerAsync(ct);
        await restart.StopServerAsync(ct);
        Check(!restart.Transferring, "QUIC server port released and rebound");
        using var setupDiscovery = new DiscoveryService(settings);
        using var setupTransfers = new TransferService(settings);
        var initial = new SimplyShareController(settings, setupDiscovery, setupTransfers, new TestClipboard(), _ => "127.0.0.1");
        data.IsSetupCompleted = false;
        await settings.SaveAsync(ct);
        await initial.InitializeAsync(ct);
        try
        {
            initial.SetupDraft.Nickname = " ";
            Check(initial.TryCompleteInitialSetup() != null && initial.IsSetupRequired, "blank setup name refused");
            initial.SetupDraft.Nickname = "새 장치";
            initial.SetupDraft.NetworkRangesText = "127.0.0.1";
            Check(initial.TryCompleteInitialSetup() == null && !initial.IsSetupRequired && settings.Settings.Nickname == "새 장치",
                "first setup saved and network services started");
        }
        finally { await initial.ShutdownAsync(ct); }
    }

    private static void CheckBoundaryInput()
    {
        List<InputEvent> os = [];
        var receiver = new BoundaryInputReceiver(os.AddRange);
        int generation = receiver.Generation;
        InputEvent[] events =
        [
            new() { Kind = InputEventKind.KeyUp, Arg1 = 65 },
            new() { Kind = InputEventKind.KeyDown, Arg1 = 0x11 },
            new() { Kind = InputEventKind.MouseDown, Arg1 = 1 },
            new() { Kind = InputEventKind.KeyDown, Arg1 = 0xffff },
            new() { Kind = InputEventKind.MouseUp, Arg1 = 2 },
            new() { Kind = InputEventKind.ScreenDown, Arg3 = 1 }
        ];
        Check(!receiver.Receive(generation, events, () => false) && os.Count == 0, "edge input without consent discarded");
        Check(receiver.Receive(generation, events, () => true) && os.Count == 2, "edge input rejects unpaired releases, bad keys and viewer events");
        receiver.Release();
        receiver.Release();
        Check(os.Count == 4 && os[2] is { Kind: InputEventKind.KeyUp, Arg1: 0x11 } &&
            os[3] is { Kind: InputEventKind.MouseUp, Arg1: 1 }, "edge revoke releases each held key and button exactly once");
        Check(!receiver.Receive(generation, events, () => true) && os.Count == 4, "edge input queued before revoke cannot replay");

        // The source monitor sits above and to the left of the primary.
        foreach (var (exit, entry, dx, dy) in new[]
        {
            (BoundarySide.Right, BoundarySide.Left, 1, 0),
            (BoundarySide.Left, BoundarySide.Right, -1, 0),
            (BoundarySide.Top, BoundarySide.Bottom, 0, -1),
            (BoundarySide.Bottom, BoundarySide.Top, 0, 1)
        })
        {
            var source = new MonitorBoundary(new(-1920, -1080, 1920, 1080), exit);
            var target = new MonitorBoundary(new(0, 0, 2560, 1600), entry);
            int x = dx == 0 ? -1440 : dx > 0 ? -1 : -1920;
            int y = dy == 0 ? -810 : dy > 0 ? -1 : -1080;
            Check(source.Crossed(x, y, dx, dy) && !source.Crossed(x, y, -dx, -dy),
                $"outward motion only on {exit} edge");
            ushort offset = source.Position(x, y);
            var start = target.Landing(offset);
            int along = dx == 0 ? start.X : start.Y;
            if (Math.Abs(along - (dx == 0 ? 640 : 400)) > 1) throw new InvalidDataException("mismatched edge height");
            os.Clear();
            var grant = receiver.Generation;
            InputEvent[] crossing =
            [
                new() { Kind = InputEventKind.KeyDown, Arg1 = 70 },
                new() { Kind = InputEventKind.BoundaryEnter, Arg1 = 70000 },
                new() { Kind = InputEventKind.BoundaryEnter, Arg1 = offset },
                new() { Kind = InputEventKind.MouseMove, Arg1 = dx * 80, Arg2 = dy * 80 },
                new() { Kind = InputEventKind.MouseDown, Arg1 = 1 },
                new() { Kind = InputEventKind.MouseMove, Arg1 = -dx * 90, Arg2 = -dy * 90 },
                new() { Kind = InputEventKind.KeyDown, Arg1 = 70 }
            ];
            Check(receiver.Receive(grant, crossing, () => true, target, target.Bounds, out var at) &&
                os.Count == 4 && os[0].DesktopPosition == start &&
                os[1].DesktopPosition == new System.Drawing.Point(start.X + dx * 80, start.Y + dy * 80) &&
                os[2].Kind == InputEventKind.MouseDown && at.HasValue && Math.Abs(at.Value - offset) <= 32,
                $"cross {exit} into {entry}, position and click before returning");
            receiver.Release();
            Check(os.Count == 5 && os[4].Kind == InputEventKind.MouseUp &&
                !receiver.Receive(receiver.Generation, events, () => true, target, target.Bounds, out _),
                "edge return releases the drag and ignores late events");
        }
    }

    internal static async Task IncompleteFileAsync(DirectoryInfo root, bool stall, CancellationToken ct)
    {
        string folder = root.CreateSubdirectory("incomplete").FullName;
        var local = new LocalSettings("temporary server", FreePort(), folder);
        local.Settings.NetworkRanges = ["127.0.0.1"];
        var target = PeerInvite.Parse(PeerInvite.Create(local.Settings, "127.0.0.1"), new())!;
        using var receiver = new TransferServer(local);
        receiver.TransferRequested += _ => Task.FromResult(true);
        await receiver.StartAsync(ct);
        var request = new TransferRequest
        {
            SenderNickname = "local", SenderDeviceId = "tester42", SenderPort = target.Port,
            CertificateHash = QuicTransport.Fingerprint, Type = TransferType.File,
            Files = [new() { RelativePath = "interrupted.bin", Size = 32 }], TotalSize = 32
        };
        bool HasTemp() => Directory.EnumerateFiles(folder, "*.partial").Any();
        async Task Suspend()
        {
            await NativeChecks.WaitAsync(HasTemp, "receiver created temporary file", ct);
            if (stall)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                await NativeChecks.WaitAsync(() => !HasTemp(), "inactivity deadline", ct, 36500);
                Check(elapsed.Elapsed > TransferChunks.InactivityTimeout - TimeSpan.FromSeconds(2),
                    "stall expired only after the 30 second inactivity limit");
                stall = false;
            }
            else await receiver.StopAsync(ct);
        }
        if (stall)
        {
            Check(await UpdateChecks.SendRequestAsync(target,request,ct,Suspend) && !Directory.EnumerateFiles(folder).Any(),
                "stalled receiver clears partial output and remains usable");
        }
        Check(await UpdateChecks.SendRequestAsync(target,request,ct,Suspend) && !receiver.Transferring &&
            !Directory.EnumerateFiles(folder).Any(), "shutdown waits for active transfer cleanup");
    }

    internal static async Task FilesAsync(DeviceInfo target, LocalSettings receiver, TransferService server, TransferService client,
        DirectoryInfo root, bool large, CancellationToken ct)
    {
        var saved = new ConcurrentQueue<string>();
        void Record(string sender, string id, IReadOnlyList<string> paths)
        {
            foreach (string file in paths) saved.Enqueue(file);
        }
        server.FilesReceived += Record;
        async Task WaitIdle()
        {
            while (client.Transferring || server.Transferring) await Task.Delay(10, ct);
        }
        try
        {
            var request = new TransferRequest
            {
                SenderNickname="test", SenderDeviceId="tester01", SenderPort=target.Port, CertificateHash=QuicTransport.Fingerprint,
                Type=TransferType.File, Files=[new(){ RelativePath="../outside.txt",Size=0 }]
            };
            Check(!await UpdateChecks.SendRequestAsync(target,request,ct) && !File.Exists(Path.Combine(root.FullName,"outside.txt")),
                "parent path rejected before file creation");
            Check(!await UpdateChecks.SendRequestAsync(target,request with { Files=[new(){ RelativePath="bad.txt",Size=2 }] },ct),
                "inconsistent file manifest rejected");
            Check(!await UpdateChecks.SendRequestAsync(target,request with { Files=[new(){ RelativePath="folder/NUL.txt",Size=0 }] },ct),
                "reserved Windows path refused before prompting");
            var copy = Path.Combine(root.FullName,"동시 전송.bin");
            var block = new byte[1024*1024];
            new Random(716).NextBytes(block);
            await File.WriteAllBytesAsync(copy,block,ct);
            await Task.WhenAll(Enumerable.Range(0,6).Select(_ => client.SendFilesAsync(target,[copy],ct)));
            await WaitIdle();
            Check(saved.Count==6 && saved.Distinct().Count()==6 && saved.All(f=>File.ReadAllBytes(f).SequenceEqual(block)),
                "6 simultaneous QUIC transfers preserve colliding names");
            saved.Clear();
            var source=Path.Combine(root.FullName,large ? "1GiB+17.bin" : "cancel.bin");
            await using (var output=File.Create(source))
            {
                for (int i=0;i<(large ? 1024 : 16);i++)
                {
                    BitConverter.TryWriteBytes(block.AsSpan(),i);
                    await output.WriteAsync(block,ct);
                }
                await output.WriteAsync(block.AsMemory(0,17),ct);
            }
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool cancelled=false;
            void Cancel(TransferProgress p)
            {
                if (p.Status==TransferStatus.InProgress) cancel.Cancel();
                if (p.Status==TransferStatus.Cancelled) cancelled=true;
            }
            client.ProgressChanged += Cancel;
            try
            {
                await client.SendFilesAsync(target,[source],cancel.Token);
                throw new InvalidDataException("cancellation ignored");
            }
            catch(OperationCanceledException) when (cancelled && !ct.IsCancellationRequested) {}
            finally { client.ProgressChanged -= Cancel; }
            await WaitIdle();
            Check(saved.IsEmpty && !Directory.EnumerateFiles(receiver.Settings.DownloadPath,"*.partial",SearchOption.AllDirectories).Any()
                && !File.Exists(Path.Combine(receiver.Settings.DownloadPath,Path.GetFileName(source))), "mid-transfer cancellation cleans partial files");
            if (!large) return;
            long allocated=GC.GetTotalAllocatedBytes();
            long last=0;
            int notifications=0;
            void OnProgress(TransferProgress p)
            {
                if (p.BytesTransferred < last || p.PeerDeviceId != target.DeviceId || p.Progress is < 0 or > 1)
                    throw new InvalidDataException("progress");
                last=p.BytesTransferred;
                notifications++;
            }
            client.ProgressChanged+=OnProgress;
            var clock=System.Diagnostics.Stopwatch.StartNew();
            try { await client.SendFilesAsync(target,[source],ct); }
            finally { client.ProgressChanged-=OnProgress; }
            clock.Stop();
            await WaitIdle();
            long size = new FileInfo(source).Length;
            double mib= (GC.GetTotalAllocatedBytes()-allocated)/1048576.0;
            await using var original = File.OpenRead(source);
            await using var received = File.OpenRead(saved.Single());
            var expected = await System.Security.Cryptography.SHA256.HashDataAsync(original,ct);
            var actual = await System.Security.Cryptography.SHA256.HashDataAsync(received,ct);
            Check(last==size && received.Length==size && actual.SequenceEqual(expected),
                $"1GiB+17 QUIC SHA256={Convert.ToHexString(actual)} seconds={clock.Elapsed.TotalSeconds:F2} MiB/s={size/1048576.0/clock.Elapsed.TotalSeconds:F1} progress={notifications} managed_alloc_MiB={mib:F1}");
        }
        finally { server.FilesReceived-=Record; }
    }

    internal static async Task QuickAsync(DeviceInfo target, LocalSettings receiver, TransferService server,
        TransferService client, DirectoryInfo root, CancellationToken token)
    {
        var second = new LocalSettings("two",FreePort(),Path.Combine(root.FullName,"second-device"));
        second.Settings.NetworkRanges = ["127.0.0.1"];
        using var other = new TransferService(second);
        var secondDevice = PeerInvite.Parse(PeerInvite.Create(second.Settings,"127.0.0.1"),new())!;
        var devices = new List<DeviceInfo>{target,secondDevice};
        var clipboard = new TestClipboard();
        var inbox = new ConcurrentQueue<string>();
        var ui = new ConcurrentQueue<Action>();
        var status = "";
        var quick = new QuickTransfer(client,clipboard,ui.Enqueue,value => status=value,token);
        void Received(string sender,string id,string text) => inbox.Enqueue(text);
        void Drain() { while(ui.TryDequeue(out var next)) next(); }
        server.TextReceived+=Received;
        other.TextReceived+=Received;
        other.TransferRequested+= req => Task.FromResult(req.TextContent!="decline");
        await other.StartServerAsync(token);
        try
        {
            quick.Toggle();
            clipboard.Change("이전 텍스트");
            clipboard.Change(null);
            quick.Prepare(devices, target);
            Check(!quick.HasText && quick.Pending == null, "cleared or non-text clipboard cannot offer previous data");
            clipboard.Change("처음");
            quick.Prepare(devices,target);
            Check(quick.Pending!.Targets.Length==1 && !quick.Sending && inbox.IsEmpty,"quick send targets only selected device by default");
            quick.Cancel();
            Check(quick.Pending==null && inbox.IsEmpty,"quick send cancelled before confirmation");
            quick.All=true;
            quick.Prepare(devices,target);
            clipboard.Change("변경 후");
            devices.Clear();
            quick.Send();
            await quick.Active.WaitAsync(token);
            Drain();
            Check(inbox.Count==2 && inbox.All(t=>t=="처음") && status=="전송 완료 2대","confirmed recipients and clipboard captured once for 2 QUIC peers");
            inbox.Clear();
            devices.AddRange([target,secondDevice]);
            quick.Toggle();
            quick.All=true;
            clipboard.Change("decline");
            quick.Prepare(devices,null);
            quick.Send();
            await quick.Active.WaitAsync(token);
            Drain();
            Check(inbox.Count==1 && status=="전송 완료 1대 · 거절 1대","multi-device result separates declined from sent");
            var file = Path.Combine(root.FullName,"group.txt");
            File.WriteAllText(file,"각 기기에 같은 파일");
            quick.Toggle();
            quick.All=true;
            quick.Prepare(devices,null,[file]);
            quick.Send();
            await quick.Active.WaitAsync(token);
            Drain();
            Check(status=="전송 완료 2대" && new[]{second,receiver}.All(s=>
                File.ReadAllText(Path.Combine(s.Settings.DownloadPath,"group.txt"))=="각 기기에 같은 파일"),
                "quick file delivery to 2 QUIC peers without opening chat");
        }
        finally
        {
            server.TextReceived-=Received;
            await other.StopServerAsync(token);
        }
    }

    internal static void Frames()
    {
        var rng = new Random(91);
        const int w = 137, h = 73;
        var scratch = new byte[w*h*4];
        var source = new ScreenFrame(w,h,new byte[scratch.Length]);
        rng.NextBytes(source.Pixels);
        var output = ScreenFrame.Decode(source.Encode());
        var buffers = new ScreenBuffers();
        for (int i = 0; i < 200; i++)
        {
            var next = source with { Pixels = source.Pixels.ToArray() };
            switch (i % 5)
            {
                case 0: next.Pixels[0] ^= 64; break;
                case 1: next.Pixels[^1] ^= 16; break;
                case 2: rng.NextBytes(next.Pixels); break;
                case 3: for (int j = 0; j < 18; j++) next.Pixels[rng.Next(scratch.Length)] ^= 128; break;
                default: rng.NextBytes(next.Pixels.AsSpan(w*4*42+81, 133)); break;
            }
            var patch = next.ChangesFrom(source, true, scratch)!;
            if (!patch.IsPatch || next.ChangesFrom(source, false) != next) throw new InvalidDataException("full/patch selection");
            ScreenFrame.Decode(patch.Encode(),true,buffers).ApplyTo(output);
            if (!output.Pixels.SequenceEqual(next.Pixels) || next.ChangesFrom(output,true) != null)
                throw new InvalidDataException($"differential frame {i}");
            source = next;
        }
        Check(true, "200 lossless changes, edges, suppression and full-frame compatibility");
        try
        {
            new ScreenFrame(2, 1, new byte[8], w - 1, h - 1).ApplyTo(output);
            throw new Exception("out of bounds");
        }
        catch (InvalidDataException) { Check(true,"patch outside image rejected"); }
        try
        {
            ScreenFrame.Decode([.. source.Encode(), 0]);
            throw new Exception("trailing pixels");
        }
        catch (InvalidDataException) { Check(true,"trailing image data rejected"); }

        foreach (int width in new[] { 2, 18, 1280 })
        {
            const int height = 6;
            var rgb = Colors(width, height, 2);
            var nv = new byte[width * height * 3/2];
            Nv12Pixels.Encode(rgb, nv);
            var restored = Nv12Pixels.Decode(nv, width, height, width, height);
            int error = rgb.Pixels.Zip(restored.Pixels, (a,b) => Math.Abs(a-b)).Max();
            Check(error <= 3, $"NV12 RGBA color blocks {width}x{height} max error {error}");
        }
    }

    private static ScreenFrame Colors(int width, int height, int blockSize)
    {
        byte[][] palette = [[255,0,0,255], [0,255,0,255], [0,0,255,255], [255,255,255,255], [0,0,0,255], [51,82,121,255]];
        var pixels = new byte[width*height*4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            palette[(x/blockSize + y/blockSize) % palette.Length].CopyTo(pixels, 4*(y*width+x));
        return new(width, height, pixels);
    }

    internal static void VideoColors(MediaTransform encoder, MediaTransform decoder, CancellationToken token)
    {
        int w = encoder.Width, h = encoder.Height;
        var rgb = Colors(w, h, 64);
        var nv = new byte[w*h*3/2];
        Nv12Pixels.Encode(rgb,nv);
        var decoded = decoder.Convert(encoder.Convert(nv,token),token);
        var restored = Nv12Pixels.Decode(decoded,decoder.StorageWidth,decoder.StorageHeight,w,h);
        int maxDiff = 0;
        foreach (int y in new[] { 2, h/2, h-2 })
        for (int x = 32; x < w; x += 64)
        for (int c = 0; c < 4; c++)
        {
            int offset = 4*(y*w + x) + c;
            maxDiff = Math.Max(maxDiff, Math.Abs(rgb.Pixels[offset]-restored.Pixels[offset]));
        }
        Check(maxDiff <= 14, $"H264 color and last visible row {w}x{h} storage {decoder.StorageWidth}x{decoder.StorageHeight} max error {maxDiff}");
    }

    internal static async Task SessionsAsync(DeviceInfo target, LocalSettings receiver, TransferService server, TransferService client,
        Task<ChatConnection> incoming, CancellationToken token)
    {
        using var outbound = await client.ConnectChatAsync(target,token);
        using var inbound = await incoming.WaitAsync(token);
        var alice = new LocalSettings("Alice",target.Port,receiver.Settings.DownloadPath);
        var bob = receiver;
        var aliceClipboard = new TestClipboard();
        var bobClipboard = new TestClipboard();
        var received = new ConcurrentQueue<InputEvent>();
        int frame = 1;
        ScreenFrame Draw()
        {
            var pixels = new byte[320*200*4];
            var v = Volatile.Read(ref frame);
            for (int i=0; i < v; i++) pixels[(i * 317) % pixels.Length] = (byte)(i + 1);
            return new ScreenFrame(320,200,pixels);
        }
        using var viewer = new DeviceSession(target,client,alice,aliceClipboard,() => {},_ => {},_ => {},() => {},
            _ => throw new InvalidDataException("unexpected viewer input"), Draw);
        using var host = new DeviceSession(target with { DeviceId = alice.Settings.DeviceId, Nickname = "Alice" },server,
            bob,bobClipboard,() => {},_ => {},_ => {},() => {},batch => { foreach(var e in batch) received.Enqueue(e); },Draw);
        viewer.AttachIncomingConnection(outbound,true);
        host.AttachIncomingConnection(inbound,false);
        async Task Wait(Func<bool> condition, string stage)
        {
            long start = Environment.TickCount64;
            do
            {
                viewer.DrainUiActions();
                host.DrainUiActions();
                if (condition()) return;
                if (Environment.TickCount64 - start > 4000) throw new TimeoutException(stage);
                await Task.Delay(5, token);
            } while (true);
        }
        await Wait(() => viewer.Screen?.State.ControlSupported == true && host.Screen?.State.ControlSupported == true,"control negotiation");
        viewer.SetBoundarySide(BoundarySide.Top);
        await Wait(() => host.BoundarySide == BoundarySide.Bottom,"opposite monitor edge");
        Check(viewer.IsBoundarySideEditable && !host.IsBoundarySideEditable, "edge configuration mirrored by connection initiator");
        viewer.SetClipboardSharingEnabled(true);
        await Wait(() => host.PeerClipboardEnabled,"clipboard preference");
        aliceClipboard.Change("private");
        await Task.Delay(60,token);
        Check(bobClipboard.CurrentText == null, "clipboard needs both permissions");
        host.SetClipboardSharingEnabled(true);
        await Wait(() => viewer.PeerClipboardEnabled,"second clipboard preference");
        aliceClipboard.Change("테스트 문장\n123");
        await Wait(() => bobClipboard.CurrentText == "테스트 문장\n123","clipboard forward");
        bobClipboard.Change("회신");
        await Wait(() => aliceClipboard.CurrentText == "회신","clipboard backward");
        host.SetClipboardSharingEnabled(false);
        await Wait(() => !viewer.PeerClipboardEnabled,"clipboard off");
        aliceClipboard.Change("private again");
        await Task.Delay(60,token);
        Check(bobClipboard.CurrentText == "회신" && bobClipboard.Writes == 1 && aliceClipboard.Writes == 1, "two-way clipboard, no echo, revocation");
        viewer.InputText = "안녕\n두 번째 줄";
        viewer.BeginSendText();
        await Wait(() => host.Messages.Exists(m => m.Text == "안녕\n두 번째 줄"),"device session chat");
        Check(host.Messages.Count == 1,"multiline chat reaches device session");
        host.Screen!.Start(false);
        var remote = viewer.Screen!;
        await Wait(() => remote.State.Remote != null, "screen");
        remote.TakeView(out var initial);
        using (initial)
        {
            long bytes = host.Screen.SentBytes;
            await Task.Delay(165, token);
            Check(bytes == host.Screen.SentBytes, "unchanged screen sends no more image bytes");
            for (int i = 2; i <= 6; i++)
            {
                Volatile.Write(ref frame, i);
                await Wait(() => remote.State.Remote!.Pixels[(i-1)*317] == i, "merged patches");
            }
            remote.TakeView(out var upload);
            using (upload)
                Check(initial!.Memory.Span[317] == 0 && upload!.Memory.Span.SequenceEqual(Draw().Pixels), "coalesced upload and retained frame ownership");
        }
        var control = new ScreenInput(() => viewer.CanControlScreen, viewer.SendScreenInput, () => {});
        var canvas = new Duxel.Core.UiRect(0,0,1000,800);
        var image = ScreenInput.Fit(canvas, 1600,900);
        control.Arrange(0,canvas,image);
        static nint Point(int x, int y) => (nint)((ushort)x | ((uint)(ushort)y << 16));
        var topLeft = Point((int)image.X, (int)image.Y);
        viewer.SetInputSharingEnabled(true);
        await Wait(() => host.PeerInputEnabled, "host preference");
        Check(!control.Handle(0x201,0,topLeft) && !control.Active && received.IsEmpty,"one-sided control denied");
        host.SetInputSharingEnabled(true);
        await Wait(() => viewer.CanControlScreen, "viewer permission");
        Check(!control.Handle(0x201,0,Point(4,3)) && !control.Handle(0x100,65,0) && !control.Active,"letterbox and keys before click blocked");
        await outbound.SendInputEventsAsync([
            new(){Kind=InputEventKind.ScreenKeyDown,Arg1=65},new(){Kind=InputEventKind.ScreenDown,Arg1=65536,Arg2=0,Arg3=1},
            new(){Kind=InputEventKind.KeyDown,Arg1=65}], "Alice", alice.Settings.DeviceId,target.Port,token);
        await Task.Delay(50,token);
        Check(received.IsEmpty, "unfocused, out-of-range and boundary inputs blocked during viewing");
        control.Handle(0x201,0,topLeft);
        control.Handle(0x200,0,Point(1170,850));
        control.Handle(0x202,0,Point(1170,850));
        control.Handle(0x20A,(nuint)(120 << 16),Point(500,400));
        control.Handle(0x100,0x11,0);
        control.Handle(0x100,65,0);
        control.Handle(0x101,65,0);
        control.Handle(0x204,0,Point(500,400));
        await Wait(() => received.Count >= 12 && host.UnderRemoteControl,"screen event batch");
        var events = received.ToArray();
        Check(events[0] is {Kind:InputEventKind.ScreenMove,Arg1:0,Arg2:0} && events[1].Kind==InputEventKind.MouseDown
            && events[2] is { Kind:InputEventKind.ScreenMove,Arg1:65535,Arg2:65535 } &&
            events.Any(e=> e is { Kind:InputEventKind.MouseWheel,Arg1:120 }) &&
            events.Any(e=> e is { Kind:InputEventKind.KeyUp,Arg1:65 }) &&
            events.Any(e=> e is {Kind:InputEventKind.MouseDown,Arg1:2}),"viewer click, captured drag, wheel, keyboard and right click over QUIC");
        control.Handle(0x100,27,0);
        await Wait(() => !host.UnderRemoteControl && received.Count >= 14,"Esc release");
        Check(!control.Active && received.Any(e=> e is { Kind: InputEventKind.KeyUp, Arg1: 0x11 })
            && received.Any(e=> e is {Kind: InputEventKind.MouseUp,Arg1:2}), "Esc releases held keys and buttons");
        control.Handle(0x201,0,topLeft);
        await Wait(() => host.UnderRemoteControl,"focus enter");
        control.Handle(8,0,0);
        await Wait(() => !host.UnderRemoteControl,"focus leave");
        Check(!control.Active && !control.Handle(0x100,65,0), "focus loss ends control");
        control.Handle(0x201,0,topLeft);
        await Wait(() => host.UnderRemoteControl,"enter before revoke");
        host.SetInputSharingEnabled(false);
        Check(!host.UnderRemoteControl && received.Last().Kind == InputEventKind.MouseUp, "host revocation releases drag immediately");
        await Wait(() => !viewer.CanControlScreen, "remote revoke");
        control.Arrange(0,canvas,image);
        host.Screen.Stop();
        await Wait(() => !host.Screen.State.Sharing && remote.State.Remote == null && !viewer.IsInputSharingEnabled,"stop control");
        Check(!control.Active && !viewer.CanControlScreen && !host.IsInputSharingEnabled, "screen stop does not arm edge control");
    }

    private sealed class TestClipboard : IClipboardService
    {
        public event Action<string>? ClipboardTextChanged;
        public string? CurrentText { get; private set; }
        internal int Writes { get; private set; }
        public bool HasText => CurrentText != null;
        public bool Start(nint window) => true;
        public void Stop() {}
        public void NotifyChange() { if (CurrentText != null) ClipboardTextChanged?.Invoke(CurrentText); }
        internal void Change(string? text) { CurrentText = text; NotifyChange(); }
        public bool SetText(string text) { Writes++; CurrentText = text; return true; }
    }
}
