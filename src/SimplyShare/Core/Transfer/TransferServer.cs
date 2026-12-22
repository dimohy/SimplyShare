using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Quic;
using System.Text;
using System.Text.Json;
using SimplyShare.Core.Crypto;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

/// <summary>
/// QUIC 기반 전송 서버 (수신 대기)
/// </summary>
public sealed class TransferServer : IDisposable
{
    private readonly Services.ISettingsService _settingsService;
    internal string ReleaseDirectory { get; init; } = AppContext.BaseDirectory;
    private QuicListener? _listener;
    private Task? _acceptLoop;
    private readonly Lock _handlersGate = new();
    private readonly HashSet<Task> _handlers = [];
    private int _activeTransfers;
    internal bool Transferring => Volatile.Read(ref _activeTransfers) > 0;
    private CancellationTokenSource? _cts;

    /// <summary>전송 요청 수신 이벤트</summary>
    public event Func<TransferRequest, Task<bool>>? TransferRequested;

    /// <summary>진행률 변경 이벤트</summary>
    public event Action<TransferProgress>? ProgressChanged;

    /// <summary>텍스트 수신 이벤트</summary>
    public event Action<string, string, string>? TextReceived; // (senderNickname, senderDeviceId, text)

    /// <summary>파일 수신 완료 이벤트</summary>
    public event Action<string, string, IReadOnlyList<string>>? FilesReceived; // (senderNickname, senderDeviceId, filePaths)

    /// <summary>QUIC 연결로 인한 피어 발견 이벤트 (UDP 발견 실패 대비)</summary>
    public event Action<DeviceInfo>? PeerConnected;

    /// <summary>Ping으로 지속 채팅 연결 수립됨 이벤트</summary>
    public event Action<ChatConnection>? ChatEstablished;

    public TransferServer(Services.ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_listener != null) throw new InvalidOperationException("QUIC 수신기가 이미 실행 중입니다.");
        _cts?.Dispose();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var port = _settingsService.Settings.TransferPort;

        _listener = await QuicTransport.ListenAsync(port, _cts.Token);
        _settingsService.Settings.BoundTransferPort = port;

        _acceptLoop = AcceptClientsAsync(_listener, _cts.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        _cts?.Cancel();
        if (Interlocked.Exchange(ref _listener, null) is { } listener) await listener.DisposeAsync();
        if (_acceptLoop != null) await _acceptLoop.WaitAsync(cancellationToken);
        // No more handlers can be added once the accept loop has stopped.
        Task[] pending;
        lock (_handlersGate) pending = [.. _handlers];
        await Task.WhenAll(pending).WaitAsync(cancellationToken);
        _settingsService.Settings.BoundTransferPort = 0;
    }

    private async Task AcceptClientsAsync(QuicListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptConnectionAsync(cancellationToken);
                var task = ProcessClientAsync(client, cancellationToken);
                lock (_handlersGate) _handlers.Add(task);
                _ = task.ContinueWith(static (completed, state) =>
                {
                    var server = (TransferServer)state!;
                    lock (server._handlersGate) server._handlers.Remove(completed);
                }, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is QuicException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
            {
                AppLogger.Log(nameof(TransferServer), ex.Message);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    private async Task ProcessClientAsync(QuicConnection client, CancellationToken cancellationToken)
    {
        try { await HandleClientAsync(client, cancellationToken); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested) AppLogger.Log(nameof(TransferServer), e.Message);
        }
    }

    private async Task HandleClientAsync(QuicConnection client, CancellationToken cancellationToken)
    {
        // Ping → ChatConnection으로 소유권 이전 시 자동 해제 방지용 플래그
        var ownedByChat = false;
        bool transferring = false;
        var crypto = new CryptoService();

        QuicStream? stream = null;
        try
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshake.CancelAfter(TimeSpan.FromSeconds(10));
            stream = await client.AcceptInboundStreamAsync(handshake.Token);

            // 1. 키 교환
            await PerformKeyExchangeAsync(stream, crypto, handshake.Token);

            // 2. 전송 요청 수신 (암호화된)
            var requestData = await ReadEncryptedMessageAsync(stream, crypto, handshake.Token);
            var request = JsonSerializer.Deserialize(requestData, AppJsonContext.Default.TransferRequest);
            var certificateHash = client.RemoteCertificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
            if (request is null || !QuicTransport.ValidPin(request.CertificateHash) ||
                !string.Equals(certificateHash, request.CertificateHash, StringComparison.Ordinal) ||
                request.SenderPort is < 1 or > 65535 ||
                request.SenderDeviceId is not { Length: >= 6 and <= 128 } || string.IsNullOrWhiteSpace(request.SenderNickname) ||
                !request.SenderDeviceId.All(char.IsAsciiLetterOrDigit) || request.SenderNickname.Length > 128 ||
                request.SenderNickname.Any(char.IsControl) ||
                !NetworkRangeFilter.IsInRange(client.RemoteEndPoint.Address.ToString(), _settingsService.Settings.NetworkRanges))
                return;

            // ★ 모든 QUIC 연결에서 피어 정보 알림 (UDP 단방향 실패 대비)
            var remoteIp = client.RemoteEndPoint.Address.ToString();
            var peerDevice = new DeviceInfo
            {
                DeviceId = request.SenderDeviceId,
                Nickname = request.SenderNickname,
                CertificateHash = request.CertificateHash,
                IpAddress = remoteIp,
                Port = request.SenderPort,
                LastSeen = DateTime.UtcNow,
                IsOnline = true
            };
            PeerConnected?.Invoke(peerDevice);

            // 3-A. Ping → 지속 채팅 연결로 전환 (소유권을 ChatConnection에 이전)
            if (request.Type is TransferType.Ping)
            {
                await SendEncryptedMessageAsync(stream, crypto,
                    JsonSerializer.Serialize(new TransferMessage { Type = TransferMessageType.TransferAccepted },
                        AppJsonContext.Default.TransferMessage),
                    cancellationToken);

                var chatConn = new ChatConnection(client, stream, crypto,
                    request.SenderDeviceId, request.SenderNickname);
                if (ChatEstablished is not { } established) return;
                established(chatConn);
                ownedByChat = true;
                // ★ StartReceiveLoop은 ChatEstablished 수신자가 호출

                AppLogger.Trace(nameof(TransferServer), "기기 연결 수립");
                return;
            }

            Interlocked.Increment(ref _activeTransfers);
            transferring = true;
            // 3-B. 타입별 처리
            if (request.Type is TransferType.AppUpdate)
            {
                await SendUpdateAsync(request, stream, crypto, cancellationToken);
                return;
            }

            // 4. 수락/거부 확인
            var valid = request.Type == TransferType.Text && request.TextContent is { Length: > 0 and <= 1_048_576 } ||
                (request.Type is TransferType.File or TransferType.Files && ValidFiles(request));
            var accepted = valid && TransferRequested is not null && await TransferRequested.Invoke(request).WaitAsync(cancellationToken);
            var responseType = accepted
                ? TransferMessageType.TransferAccepted
                : TransferMessageType.TransferRejected;

            await SendEncryptedMessageAsync(stream, crypto,
                JsonSerializer.Serialize(new TransferMessage { Type = responseType },
                    AppJsonContext.Default.TransferMessage),
                cancellationToken);

            if (!accepted)
                return;

            // 4. 데이터 수신
            var transferId = Guid.NewGuid().ToString("N")[..8];

            if (request.Type is TransferType.Text)
            {
                TextReceived?.Invoke(request.SenderNickname, request.SenderDeviceId, request.TextContent ?? string.Empty);
            }
            else
            {
                List<string> receivedFiles;
                try { receivedFiles = await ReceiveFilesAsync(stream, crypto, request, transferId, cancellationToken); }
                catch
                {
                    ProgressChanged?.Invoke(new TransferProgress
                    {
                        TransferId = transferId, TotalBytes = request.TotalSize,
                        Status = cancellationToken.IsCancellationRequested ? TransferStatus.Cancelled : TransferStatus.Failed,
                        PeerNickname = request.SenderNickname, PeerDeviceId = request.SenderDeviceId,
                        Direction = TransferDirection.Receive
                    });
                    throw;
                }
                await SendEncryptedMessageAsync(stream, crypto,
                    JsonSerializer.Serialize(new TransferMessage { Type = TransferMessageType.TransferAccepted },
                        AppJsonContext.Default.TransferMessage), cancellationToken);
                FilesReceived?.Invoke(request.SenderNickname, request.SenderDeviceId, receivedFiles);
            }

            // 5. 완료 확인
            var progress = new TransferProgress
            {
                TransferId = transferId,
                TotalBytes = request.TotalSize,
                BytesTransferred = request.TotalSize,
                Status = TransferStatus.Completed,
                PeerNickname = request.SenderNickname, PeerDeviceId = request.SenderDeviceId,
                Direction = TransferDirection.Receive
            };
            ProgressChanged?.Invoke(progress);
        }
        catch (Exception ex)
        {
            AppLogger.Log(nameof(TransferServer), ex.Message);
        }
        finally
        {
            if (transferring) Interlocked.Decrement(ref _activeTransfers);
            // ChatConnection으로 소유권이 이전되지 않은 경우에만 리소스 해제
            if (!ownedByChat)
            {
                crypto.Dispose();
                if (stream != null)
                {
                    try
                    {
                        stream.CompleteWrites();
                        await stream.WritesClosed.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
                    {
                        AppLogger.Log(nameof(TransferServer), ex.Message);
                    }
                    await stream.DisposeAsync();
                }
                await client.DisposeAsync();
            }
        }
    }

    private async Task SendUpdateAsync(TransferRequest request, QuicStream stream, CryptoService crypto, CancellationToken cancellationToken)
    {
        UpdateBundle? release = null;
        if (request.TextContent == UpdateBundle.Protocol)
        {
            try { release = UpdateBundle.Verify(ReleaseDirectory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                AppLogger.Log(nameof(TransferServer), $"배포 서명 확인 실패: {error.Message}");
            }
        }
        var response = release == null ? TransferMessageType.TransferRejected : TransferMessageType.TransferAccepted;
        await SendEncryptedMessageAsync(stream, crypto, JsonSerializer.Serialize(new TransferMessage { Type = response },
            AppJsonContext.Default.TransferMessage), cancellationToken);
        if (release == null) return;

        await SendRawAsync(stream, crypto.Encrypt(release.SignedData), cancellationToken);
        using var chunks = new TransferChunks(stream, crypto);
        for (int i = 0; i < UpdateBundle.Files.Length; i++)
        {
            await using var streamIn = File.OpenRead(Path.Combine(ReleaseDirectory, UpdateBundle.Files[i]));
            if (streamIn.Length != release.Length(i)) throw new IOException("배포 파일이 변경됐습니다.");
            for (long remaining = streamIn.Length; remaining > 0;)
            {
                remaining -= await chunks.SendAsync(streamIn, remaining, cancellationToken);
            }
        }
    }

    private async Task PerformKeyExchangeAsync(QuicStream stream, CryptoService crypto, CancellationToken cancellationToken)
    {
        // 내 공개 키 전송
        var myPublicKey = crypto.ExportPublicKey();
        await SendRawAsync(stream, myPublicKey, cancellationToken);

        // 상대방 공개 키 수신
        var peerPublicKey = await ReadRawAsync(stream, cancellationToken);
        crypto.DeriveSessionKey(peerPublicKey);
    }

    private static bool ReservedName(string name)
    {
        // Windows treats device names as reserved even when followed by an extension.
        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    private bool ValidFiles(TransferRequest request)
    {
        if (request.Files is not { Count: > 0 } || request.TotalSize < 0) return false;
        var remaining = request.TotalSize;
        foreach (var item in request.Files)
        {
            if (item == null || item.Size < 0 || item.Size > remaining || (item.IsDirectory && item.Size != 0) ||
                string.IsNullOrWhiteSpace(item.RelativePath) || Path.IsPathRooted(item.RelativePath)) return false;
            foreach (var name in item.RelativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                if (name is "" or "." or ".." || name.EndsWith('.') || name.EndsWith(' ') ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || ReservedName(name)) return false;
            remaining -= item.Size;
        }
        if (remaining != 0) return false;
        var root = Path.GetPathRoot(Path.GetFullPath(_settingsService.Settings.DownloadPath))!;
        return root.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).AvailableFreeSpace >= request.TotalSize;
    }

    private async Task<List<string>> ReceiveFilesAsync(QuicStream stream, CryptoService crypto,
        TransferRequest request, string transferId, CancellationToken cancellationToken)
    {
        var downloadPath = _settingsService.Settings.DownloadPath;
        Directory.CreateDirectory(downloadPath);

        long totalReceived = 0;
        var receivedPaths = new List<string>();
        using var chunks = new TransferChunks(stream, crypto);

        foreach (var fileInfo in request.Files)
        {
            var targetDir = downloadPath;
            var folder = fileInfo.IsDirectory ? fileInfo.RelativePath : Path.GetDirectoryName(fileInfo.RelativePath);
            if (!string.IsNullOrEmpty(folder))
            {
                foreach (var part in folder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                {
                    targetDir = Path.Combine(targetDir, part);
                    if ((Directory.CreateDirectory(targetDir).Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("연결된 폴더에는 파일을 저장할 수 없습니다.");
                }
            }
            if (fileInfo.IsDirectory) continue;
            var target = Path.Combine(targetDir, Path.GetFileName(fileInfo.RelativePath));
            var temp = Path.Combine(targetDir, $".{Guid.NewGuid():N}.partial");
            await using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                NetworkDefaults.FileChunkSize, FileOptions.Asynchronous);
            try
            {
                long remaining = fileInfo.Size;
                while (remaining > 0)
                {
                    int count = await chunks.ReceiveAsync(output, remaining, cancellationToken);
                    remaining -= count;
                    totalReceived += count;
                    if (!chunks.ReportProgress(totalReceived, request.TotalSize)) continue;
                    ProgressChanged?.Invoke(new TransferProgress
                    {
                        TransferId = transferId, CurrentFileName = fileInfo.RelativePath,
                        BytesTransferred = totalReceived, TotalBytes = request.TotalSize,
                        Status = TransferStatus.InProgress, PeerNickname = request.SenderNickname, PeerDeviceId = request.SenderDeviceId,
                        Direction = TransferDirection.Receive
                    });
                }
                await output.DisposeAsync();
                receivedPaths.Add(CommitReceivedFile(temp, target));
            }
            catch
            {
                await output.DisposeAsync();
                File.Delete(temp);
                throw;
            }
        }

        return receivedPaths;
    }

    private static string CommitReceivedFile(string temp, string target)
    {
        var folder = Path.GetDirectoryName(target)!;
        var name = Path.GetFileNameWithoutExtension(target);
        var extension = Path.GetExtension(target);
        for (int i = 0; ; i++)
        {
            string destination = i == 0 ? target : Path.Combine(folder, $"{name}({i}){extension}");
            if (Path.Exists(destination)) continue;
            try { File.Move(temp, destination); return destination; }
            catch (IOException) when (Path.Exists(destination)) { } // Concurrent transfer won this name.
        }
    }

    // --- 저수준 프레임 읽기/쓰기 ---

    private static async Task SendRawAsync(QuicStream stream, byte[] data, CancellationToken cancellationToken)
    {
        var lengthBytes = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length));
        await stream.WriteAsync(lengthBytes, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<byte[]> ReadRawAsync(QuicStream stream, CancellationToken cancellationToken)
    {
        var lengthBytes = new byte[4];
        await stream.ReadExactlyAsync(lengthBytes, cancellationToken);
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(lengthBytes));

        if (length is <= 0 or > 16777216) throw new InvalidDataException("잘못된 메시지 길이");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        return data;
    }

    private static async Task SendEncryptedMessageAsync(QuicStream stream, CryptoService crypto,
        string json, CancellationToken cancellationToken)
    {
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var encrypted = crypto.Encrypt(plainBytes);
        await SendRawAsync(stream, encrypted, cancellationToken);
    }

    private static async Task<string> ReadEncryptedMessageAsync(QuicStream stream, CryptoService crypto,
        CancellationToken cancellationToken)
    {
        var encrypted = await ReadRawAsync(stream, cancellationToken);
        var decrypted = crypto.Decrypt(encrypted);
        return Encoding.UTF8.GetString(decrypted);
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _cts?.Dispose();
    }
}
