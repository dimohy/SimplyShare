using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Net.NetworkInformation;
using SimplyShare.Services;
using static NativeChecks;
using System.Net.Sockets;
using System.Text.Json;
using SimplyShare.Core;
using SimplyShare.Core.Crypto;
using SimplyShare.Core.Transfer;
using SimplyShare.Models;

internal static class UpdateChecks
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
        Console.WriteLine($"PASS {message}");
    }

    internal static async Task<bool> SendRequestAsync(DeviceInfo source, TransferRequest request, CancellationToken ct, Func<Task>? afterAccept = null)
    {
        await using var connection = await QuicTransport.ConnectAsync(source,ct);
        await using var stream = await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional,ct);
        using var crypto = new CryptoService();
        async Task Send(byte[] buffer)
        {
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size,buffer.Length);
            await stream.WriteAsync(size,ct);
            await stream.WriteAsync(buffer,ct);
        }
        async Task<byte[]> Read()
        {
            var size = new byte[4];
            await stream.ReadExactlyAsync(size,ct);
            int n = BinaryPrimitives.ReadInt32BigEndian(size);
            if (n is < 1 or > 65536) throw new InvalidDataException();
            var packet = new byte[n];
            await stream.ReadExactlyAsync(packet,ct);
            return packet;
        }
        await Send(crypto.ExportPublicKey());
        crypto.DeriveSessionKey(await Read());
        await Send(crypto.Encrypt(JsonSerializer.SerializeToUtf8Bytes(request,AppJsonContext.Default.TransferRequest)));
        var response = JsonSerializer.Deserialize(crypto.Decrypt(await Read()),AppJsonContext.Default.TransferMessage);
        if (response?.Type != TransferMessageType.TransferAccepted) return false;
        if (afterAccept != null) await afterAccept();
        return true;
    }

    private static async Task ExpectInvalid(Func<Task> operation, string name)
    {
        try { await operation(); }
        catch (InvalidDataException) { Check(true,name); return; }
        throw new InvalidDataException($"Expected rejection: {name}");
    }

    internal static async Task RunAsync(string baseline, string candidate, DirectoryInfo root, bool native, CancellationToken ct)
    {
        var previous = UpdateBundle.Verify(baseline);
        var release = UpdateBundle.Verify(candidate);
        string version = release.Version.ToString();
        release.RequireUpgrade(previous.Version,version);
        string app = root.CreateSubdirectory("업데이트 설치 시험").FullName;
        foreach (var name in UpdateBundle.Components)
            File.Copy(Path.Combine(baseline,name),Path.Combine(app,name));
        string marker = Path.Combine(app, "사용자 파일.txt");
        await File.WriteAllTextAsync(marker,"unchanged",ct);
        bool Consistent(UpdateBundle expected) => UpdateBundle.Verify(app).SignedData.AsSpan().SequenceEqual(expected.SignedData)
            && File.ReadAllText(marker) == "unchanged";
        var cfg = new LocalSettings("release",FeatureChecks.FreePort(),app);
        cfg.Settings.NetworkRanges = ["127.0.0.1"];
        var source = PeerInvite.Parse(PeerInvite.Create(cfg.Settings,"127.0.0.1"),new())! with { Version = version };
        using var server = new TransferServer(cfg){ ReleaseDirectory = Path.GetFullPath(candidate) };
        await server.StartAsync(ct);
        var client = new TransferClient(new LocalSettings("install",FeatureChecks.FreePort(),app))
            { InstallDirectory = app, InstalledVersion = previous.Version };
        var request = new TransferRequest { Type=TransferType.AppUpdate, SenderNickname="legacy",
            CertificateHash=QuicTransport.Fingerprint,SenderDeviceId="legacy123",SenderPort=cfg.Settings.TransferPort };
        Check(!await SendRequestAsync(source, request, ct), "legacy unsigned EXE request refused");
        await ExpectInvalid(() => client.RequestUpdateAsync(source with { Version="99.0.0" },ct),"advertised version mismatch refused");
        var currentClient = new TransferClient(cfg){ InstallDirectory=app,InstalledVersion=release.Version };
        await ExpectInvalid(() => currentClient.RequestUpdateAsync(source,ct),"same version refused");
        await ExpectInvalid(() => Task.Run(() => previous.RequireUpgrade(release.Version,previous.Version.ToString()),ct),
            "downgrade refused");
        var invalid = release.SignedData.ToArray();
        invalid[^1] ^= 1;
        await ExpectInvalid(() => Task.Run(() => UpdateBundle.Authenticate(invalid),ct),"incorrect signature refused");
        await ExpectInvalid(() => Task.Run(() => UpdateBundle.Authenticate(invalid[..^1]),ct),"truncated signature refused");
        async Task<string> Fetch() => await client.RequestUpdateAsync(source,ct) ?? throw new InvalidDataException("missing update");
        var job = await Fetch();
        var next = Path.Combine(job, AutoUpdater.Next);
        Check(Consistent(previous) && UpdateBundle.Verify(next).SignedData.SequenceEqual(release.SignedData),
            $"QUIC full release {previous.Version} -> {version}, no installation before confirmation");
        AutoUpdater.Discard(job);
        Check(!Directory.Exists(job) && Consistent(previous),"decline clears only staged files");
        job = await Fetch();
        next = Path.Combine(job,AutoUpdater.Next);
        var dll = Path.Combine(next,"msquic.dll");
        await File.AppendAllTextAsync(dll,"modified",ct);
        await ExpectInvalid(() => Task.Run(() => AutoUpdater.Prepare(job,version),ct),"tampered DLL stopped before restart");
        AutoUpdater.Discard(job);
        Check(Consistent(previous) && !Directory.Exists(job),"tampered stage removed and old installation intact");
        job = await Fetch();
        AutoUpdater.Prepare(job,version);
        string stagedLibrary = Path.Combine(job, AutoUpdater.Next, "msquic.dll");
        await File.AppendAllTextAsync(stagedLibrary, "corrupted", ct);
        Check(!await AutoUpdater.InstallAsync(job, version, (_,_) => Task.FromResult(true), ct)
            && Consistent(previous), "tampering after preparation stopped before file replacement");
        File.Copy(Path.Combine(candidate, "msquic.dll"), stagedLibrary, true);
        using (File.Open(Path.Combine(app,"msquic.dll"),FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            bool launched = false;
            bool installed = await AutoUpdater.InstallAsync(job,version,(_,_) => Task.FromResult(launched = true),ct);
            Check(!installed && !launched && Consistent(previous), "locked DLL causes rollback after partial replacement");
        }
        bool reachedStartup = false;
        bool accepted = await AutoUpdater.InstallAsync(job,version,(_,_) =>
        {
            reachedStartup = Consistent(release);
            return Task.FromResult(false);
        },ct);
        Check(reachedStartup && !accepted && Consistent(previous),"new version startup failure restores entire original release");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            Check(!await AutoUpdater.InstallAsync(job,version,(_,_)=>Task.FromResult(true),cancel.Token)
                && Consistent(previous), "cancelled installation leaves previous version intact");
        }
        var saved = UpdateBundle.Verify(Path.Combine(job,"previous"));
        Check(saved.SignedData.SequenceEqual(previous.SignedData),"backup survives failed retries");
        if (native)
        {
            await NativeRollbackAsync(app, job, version, ct);
            Check(!Directory.Exists(job) && Consistent(previous), "port contention rolled back, exact original release and user data intact");
            await NativeRestartAsync(app, cfg, previous, release, ct);
        }
        else
        {
            Check(await AutoUpdater.InstallAsync(job,version,(_,_)=>Task.FromResult(Consistent(release)),ct),
                "startup accepted only after all files installed");
            AutoUpdater.Discard(job,finished:true);
        }
        Check(!Directory.Exists(job) && Consistent(release), "update complete and verified, user files preserved");
        await server.StopAsync(ct);
        // Keep the evidence, not another installation of the signed binaries.
        // Only clean the exact temporary files created by this successful run.
        UpdateBundle.RejectLink(root.FullName);
        UpdateBundle.RejectLink(app);
        string[] generated = [.. UpdateBundle.Components.Select(name => Path.Combine(app, name)), marker];
        if (!Directory.EnumerateFileSystemEntries(app).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(generated)
            || !Consistent(release)) throw new InvalidDataException("Unexpected files in update test installation");
        var hashes = new List<string>();
        long bytes = 0;
        foreach (string path in generated)
        {
            UpdateBundle.RejectLink(path);
            using var input = await WaitForReleaseAsync(() => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None), ct);
            bytes += input.Length;
            hashes.Add($"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input))}  {Path.GetFileName(path)}");
        }
        string receipt = Path.Combine(root.FullName, "verified-update.txt");
        await File.WriteAllLinesAsync(receipt, [$"PASS {previous.Version} -> {release.Version} native={native}", .. hashes], ct);
        foreach (string path in generated)
            await WaitForReleaseAsync(() => { File.Delete(path); return true; }, ct);
        Directory.Delete(app);
        File.AppendAllText(receipt, $"Removed {generated.Length} owned test files ({bytes} bytes){Environment.NewLine}");
        Check(!Directory.Exists(app), "only the verified update test installation was cleaned up");
    }

    // Windows can keep the font or executable mapped briefly after exit.
    // Retry only sharing and lock violations, preserving other errors.
    private static async Task<T> WaitForReleaseAsync<T>(Func<T> operation, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return operation(); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(8))
            {
                await Task.Delay(125, ct);
            }
        }
    }

    private static async Task NativeRollbackAsync(string install, string job, string version, CancellationToken ct)
    {
        if (Process.GetProcessesByName("SimplyShare").Any()) throw new InvalidOperationException("A local instance must not be running");
        var local = new SettingsService();
        await local.LoadAsync(ct);
        if (!local.Settings.IsSetupCompleted) throw new InvalidOperationException("Native setup incomplete");
        string app = Path.Combine(install, UpdateBundle.Executable);
        string backup = Path.Combine(job, "previous");
        using var busy = new UdpClient(AddressFamily.InterNetwork);
        busy.Client.ExclusiveAddressUse = true;
        busy.Client.Bind(new IPEndPoint(IPAddress.Any, local.Settings.TransferPort));
        using var before = Process.Start(new ProcessStartInfo(app)
        {
            WorkingDirectory = install, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false
        })!;
        try
        {
            nint oldWindow = 0;
            await WaitAsync(() => (oldWindow = Find(before, "SimplyShare")) != 0, "original app window", ct);
            using var worker = Process.Start(new ProcessStartInfo(Path.Combine(backup, UpdateBundle.Executable))
            {
                WorkingDirectory = backup, WindowStyle = ProcessWindowStyle.Hidden, UseShellExecute = false,
                ArgumentList = { "--apply-update", before.Id.ToString(), version }
            })!;
            await Task.Delay(350, ct);
            Check(!worker.HasExited && UpdateBundle.Verify(install).Version.ToString() != version,
                "installer waits until the original process has exited");
            Post(before, oldWindow, Command, 0x2002);
            await before.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(6), ct);
            await WaitAsync(() => FileVersionInfo.GetVersionInfo(app).FileVersion == version + ".0", "candidate in place", ct);
            Check(!worker.HasExited, "candidate launched with deliberately occupied local QUIC port");
            await worker.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(42), ct);
            busy.Dispose();
            Check(worker.ExitCode == 0 && UpdateBundle.Verify(install).Version.ToString() != version,
                "native worker restored previous release after failed startup");
            await WaitAsync(() => !Directory.Exists(job), "restored instance did not confirm startup", ct, 10000);
            using var restored = Process.GetProcessesByName("SimplyShare").Single(p =>
                !p.HasExited && string.Equals(p.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase));
            Post(restored, Find(restored, "SimplyShare"), Command, 0x2002);
            await restored.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            Check(restored.ExitCode == 0, "restored native process acknowledged startup and exited normally");
        }
        finally
        {
            busy.Dispose();
            await StopTestInstallAsync(app);
        }
    }

    private static async Task StopTestInstallAsync(string app)
    {
        foreach (var process in Process.GetProcessesByName("SimplyShare"))
        {
            using (process)
            {
                if (process.HasExited || !string.Equals(process.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase)) continue;
                process.Kill();
                await process.WaitForExitAsync();
            }
        }
    }

    private static async Task NativeRestartAsync(string install, LocalSettings source, UpdateBundle previous,
        UpdateBundle release, CancellationToken ct)
    {
        if (Process.GetProcessesByName("SimplyShare").Any()) throw new InvalidOperationException("An instance is already running");
        var local = new SettingsService();
        await local.LoadAsync(ct);
        if (!local.Settings.IsSetupCompleted) throw new InvalidOperationException("Native setup incomplete");
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .First(a => a.AddressFamily == AddressFamily.InterNetwork && NetworkRangeFilter.IsInRange(a.ToString(), local.Settings.NetworkRanges));
        source.Settings.NetworkRanges = [address.ToString()];
        using var beacon = new UdpClient(new IPEndPoint(address, 0));
        var advert = new DiscoveryMessage
        {
            Type = DiscoveryMessageType.Heartbeat, DeviceId = source.Settings.DeviceId, Nickname = source.Settings.Nickname,
            Version = release.Version.ToString(), CertificateHash = QuicTransport.Fingerprint, Port = source.Settings.TransferPort
        };
        var data = JsonSerializer.SerializeToUtf8Bytes(advert, AppJsonContext.Default.DiscoveryMessage);
        string app = Path.Combine(install, UpdateBundle.Executable);
        using var prior = Process.Start(new ProcessStartInfo(app)
        {
            WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = install, UseShellExecute = false
        })!;
        string? job = null;
        Process? next = null;
        try
        {
            nint main = 0;
            await WaitAsync(() => (main = Find(prior, "SimplyShare")) != 0, "native main", ct);
            Post(prior, main, Tray, 1, 0x202);
            await WaitAsync(() => IsWindowVisible(main), "restored", ct);
            await Task.Delay(550, ct);
            await beacon.SendAsync(data, new IPEndPoint(address, local.Settings.DiscoveryPort), ct);
            await WaitAsync(() =>
            {
                job = Directory.EnumerateDirectories(install, ".SimplyShare-update-*").SingleOrDefault();
                if (job == null) return false;
                try { return UpdateBundle.Verify(Path.Combine(job, AutoUpdater.Next)).SignedData.SequenceEqual(release.SignedData); }
                catch (Exception e) when (e is IOException or InvalidDataException) { return false; }
            }, "native discovery did not stage update", ct, 15000);
            await Task.Delay(550, ct);
            bool Unchanged() => !prior.HasExited && UpdateBundle.Verify(install).SignedData.SequenceEqual(previous.SignedData)
                && !Directory.Exists(Path.Combine(job!, "previous"));
            Check(Unchanged(), "native discovery fetched and verified update over QUIC without applying it");
            await ClickAsync(prior, main, 88, 465, ct);
            await ClickAsync(prior, main, 265, 465, ct);
            await Task.Delay(450, ct);
            Check(Unchanged(), "native Later dismisses the offer, restart control inactive");
            await ClickAsync(prior, main, 193, 21, ct);
            await ClickAsync(prior, main, 265, 465, ct);
            await prior.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            Check(prior.ExitCode == 0, "reopened signed update and confirmed restart in native main window");
            await WaitAsync(() => !Directory.Exists(job), "worker did not acknowledge startup", ct, 46000);
            next = Process.GetProcessesByName("SimplyShare").SingleOrDefault(p => !p.HasExited &&
                string.Equals(p.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase));
            Check(next != null && Find(next, "SimplyShare") != 0 &&
                UpdateBundle.Verify(install).SignedData.SequenceEqual(release.SignedData),
                "Native AOT restarted, first UI frame and QUIC server acknowledged");
            Post(next!, Find(next!, "SimplyShare"), Command, 0x2002);
            await next!.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(8), ct);
            Check(next.ExitCode == 0, "new native instance exits normally");
        }
        finally
        {
            if (!prior.HasExited)
            {
                nint window = Find(prior, "SimplyShare");
                if (window != 0) Post(prior, window, Command, 0x2002);
                try { await prior.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { prior.Kill(); await prior.WaitForExitAsync(); }
            }
            next?.Dispose();
            await StopTestInstallAsync(app);
        }
    }
}
