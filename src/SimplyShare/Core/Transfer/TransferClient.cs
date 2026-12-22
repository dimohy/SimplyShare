using System.IO;
using System.Net;
using System.Net.Quic;
using System.Text;
using System.Text.Json;
using SimplyShare.Core.Crypto;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

/// <summary>
/// QUIC 기반 전송 클라이언트 (전송 측)
/// </summary>
public sealed class TransferClient
{
    private readonly Services.ISettingsService _settingsService;

    internal string InstallDirectory { get; init; } = AppContext.BaseDirectory;
    internal Version InstalledVersion { get; init; } = AppVersion.Current;

    /// <summary>진행률 변경 이벤트</summary>
    public event Action<TransferProgress>? ProgressChanged;

    public TransferClient(Services.ISettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>
    /// 대상 장치에 QUIC Ping 전송 — 자신의 존재를 알림 (UDP 단방향 실패 대비)
    /// </summary>
    public async Task SendPingAsync(DeviceInfo target, CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.Ping,
            SenderNickname = _settingsService.Settings.Nickname,
            SenderDeviceId = _settingsService.Settings.DeviceId,
            CertificateHash = QuicTransport.Fingerprint,
            SenderPort = _settingsService.Settings.AdvertisedPort,
            TotalSize = 0
        };

        await using var client = await QuicTransport.ConnectAsync(target, cancellationToken);
        using var crypto = new CryptoService();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

        await PerformKeyExchangeAsync(stream, crypto, cancellationToken);
        await SendTransferRequestAsync(stream, crypto, request, cancellationToken);
        await WaitForResponseAsync(stream, crypto, cancellationToken);
    }

    /// <summary>
    /// 대상 장치와 지속 채팅 연결 수립 — Ping 후 연결을 유지하여 양방향 텍스트 통신에 사용.
    /// 반환된 ChatConnection의 소유권은 호출자에게 이전됨.
    /// </summary>
    public async Task<ChatConnection> ConnectChatAsync(DeviceInfo target, CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.Ping,
            SenderNickname = _settingsService.Settings.Nickname,
            SenderDeviceId = _settingsService.Settings.DeviceId,
            CertificateHash = QuicTransport.Fingerprint,
            SenderPort = _settingsService.Settings.AdvertisedPort,
            TotalSize = 0
        };

        var client = await QuicTransport.ConnectAsync(target, cancellationToken);
        var crypto = new CryptoService();
        QuicStream? stream = null;
        try
        {
            stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);
            await PerformKeyExchangeAsync(stream, crypto, cancellationToken);
            await SendTransferRequestAsync(stream, crypto, request, cancellationToken);
            if (!await WaitForResponseAsync(stream, crypto, cancellationToken)) throw new IOException("채팅 연결을 거절했습니다.");

            // 연결을 유지 — ChatConnection이 소유권을 가짐
            return new ChatConnection(client, stream, crypto, target.DeviceId, target.Nickname);
        }
        catch
        {
            crypto.Dispose();
            if (stream != null) await stream.DisposeAsync();
            await client.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 텍스트를 대상 장치에 전송
    /// </summary>
    public async Task SendTextAsync(DeviceInfo target, string text, CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.Text,
            SenderNickname = _settingsService.Settings.Nickname,
            SenderDeviceId = _settingsService.Settings.DeviceId,
            CertificateHash = QuicTransport.Fingerprint,
            SenderPort = _settingsService.Settings.AdvertisedPort,
            TextContent = text,
            TotalSize = Encoding.UTF8.GetByteCount(text)
        };

        await using var client = await QuicTransport.ConnectAsync(target, cancellationToken);
        using var crypto = new CryptoService();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

        await PerformKeyExchangeAsync(stream, crypto, cancellationToken);
        await SendTransferRequestAsync(stream, crypto, request, cancellationToken);

        var accepted = await WaitForResponseAsync(stream, crypto, cancellationToken);
        if (!accepted)
            throw new OperationCanceledException("Transfer was rejected by the receiver.");
    }

    /// <summary>
    /// 파일/폴더를 대상 장치에 전송
    /// </summary>
    public async Task SendFilesAsync(DeviceInfo target, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        var sources = BuildFileList(paths, cancellationToken);
        if (sources.Count == 0) throw new IOException("보낼 파일을 찾을 수 없습니다.");
        var files = sources.Select(source => source.Info).ToList();
        var totalSize = files.Sum(f => f.Size);
        var transferId = Guid.NewGuid().ToString("N")[..8];

        var request = new TransferRequest
        {
            Type = files.Count is 1 ? TransferType.File : TransferType.Files,
            SenderNickname = _settingsService.Settings.Nickname,
            SenderDeviceId = _settingsService.Settings.DeviceId,
            CertificateHash = QuicTransport.Fingerprint,
            SenderPort = _settingsService.Settings.AdvertisedPort,
            Files = files,
            TotalSize = totalSize
        };

        await using var client = await QuicTransport.ConnectAsync(target, cancellationToken);
        using var crypto = new CryptoService();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

        await PerformKeyExchangeAsync(stream, crypto, cancellationToken);
        await SendTransferRequestAsync(stream, crypto, request, cancellationToken);

        var accepted = await WaitForResponseAsync(stream, crypto, cancellationToken);
        if (!accepted)
        {
            NotifyProgress(transferId, null, 0, totalSize, TransferStatus.Rejected, target);
            throw new OperationCanceledException("상대가 파일 수신을 거절했습니다.");
        }

        long totalSent = 0;
        try
        {
            using var chunks = new TransferChunks(stream, crypto);
            foreach (var (info, sourcePath) in sources)
            {
                if (info.IsDirectory) continue;
                await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    NetworkDefaults.FileChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (input.Length != info.Size) throw new IOException("전송 중 파일 크기가 바뀌었습니다.");
                for (long remaining = info.Size; remaining > 0;)
                {
                    var count = await chunks.SendAsync(input, remaining, cancellationToken);
                    remaining -= count;
                    totalSent += count;
                    if (chunks.ReportProgress(totalSent, totalSize))
                        NotifyProgress(transferId, info.RelativePath, totalSent, totalSize, TransferStatus.InProgress, target);
                }
            }
            if (!await WaitForResponseAsync(stream, crypto, chunks.Renew(cancellationToken))) throw new IOException("수신 확인 실패");
            NotifyProgress(transferId, null, totalSize, totalSize, TransferStatus.Completed, target);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            NotifyProgress(transferId, null, totalSent, totalSize, TransferStatus.Failed, target);
            throw new TimeoutException("30초 동안 파일 전송이 진행되지 않았습니다.", ex);
        }
        catch
        {
            NotifyProgress(transferId, null, totalSent, totalSize, cancellationToken.IsCancellationRequested
                ? TransferStatus.Cancelled : TransferStatus.Failed, target);
            throw;
        }
    }

    /// <summary>
    /// 상대 장치에서 앱 업데이트를 다운로드
    /// </summary>
    /// <returns>서명을 검증한 전체 배포본의 작업 폴더</returns>
    public async Task<string?> RequestUpdateAsync(DeviceInfo source, CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.AppUpdate,
            TextContent = UpdateBundle.Protocol,
            SenderNickname = _settingsService.Settings.Nickname,
            SenderDeviceId = _settingsService.Settings.DeviceId,
            CertificateHash = QuicTransport.Fingerprint,
            SenderPort = _settingsService.Settings.AdvertisedPort,
            TotalSize = 0
        };

        await using var client = await QuicTransport.ConnectAsync(source, cancellationToken);
        using var crypto = new CryptoService();
        await using var stream = await client.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken);

        await PerformKeyExchangeAsync(stream, crypto, cancellationToken);
        await SendTransferRequestAsync(stream, crypto, request, cancellationToken);

        var accepted = await WaitForResponseAsync(stream, crypto, cancellationToken);
        if (!accepted)
            return null;

        // 파일을 만들기 전에 공개 키, 파일 길이, 다운그레이드와 광고 버전을 확인한다.
        var seal = crypto.Decrypt(await ReadRawAsync(stream, cancellationToken, crypto.GetEncryptedLength(UpdateBundle.SealBytes)));
        var release = UpdateBundle.Authenticate(seal);
        release.RequireUpgrade(InstalledVersion, source.Version);
        var job = AutoUpdater.CreateStage(InstallDirectory);
        try
        {
            var next = Path.Combine(job, AutoUpdater.Next);
            using var chunks = new TransferChunks(stream, crypto);
            for (int i = 0; i < UpdateBundle.Files.Length; i++)
            {
                var file = Path.Combine(next, UpdateBundle.Files[i]);
                await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    NetworkDefaults.FileChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                for (long remaining = release.Length(i); remaining > 0;)
                {
                    remaining -= await chunks.ReceiveAsync(output, remaining, cancellationToken);
                }
            }
            await File.WriteAllBytesAsync(Path.Combine(next, UpdateBundle.Seal), seal, cancellationToken);
            UpdateBundle.Verify(next).RequireUpgrade(InstalledVersion, source.Version);
            return job;
        }
        catch
        {
            AutoUpdater.Discard(job);
            throw;
        }
    }

    // --- 헬퍼 메서드 ---

    private static async Task PerformKeyExchangeAsync(QuicStream stream, CryptoService crypto, CancellationToken cancellationToken)
    {
        // QUIC exposes the stream to its peer only after the first write.
        var myPublicKey = crypto.ExportPublicKey();
        await SendRawAsync(stream, myPublicKey, cancellationToken);

        var peerPublicKey = await ReadRawAsync(stream, cancellationToken);
        crypto.DeriveSessionKey(peerPublicKey);
    }

    private static async Task SendTransferRequestAsync(QuicStream stream, CryptoService crypto,
        TransferRequest request, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, AppJsonContext.Default.TransferRequest);
        var plainBytes = Encoding.UTF8.GetBytes(json);
        var encrypted = crypto.Encrypt(plainBytes);
        await SendRawAsync(stream, encrypted, cancellationToken);
    }

    private static async Task<bool> WaitForResponseAsync(QuicStream stream, CryptoService crypto,
        CancellationToken cancellationToken)
    {
        var encrypted = await ReadRawAsync(stream, cancellationToken);
        var decrypted = crypto.Decrypt(encrypted);
        var json = Encoding.UTF8.GetString(decrypted);
        var response = JsonSerializer.Deserialize(json, AppJsonContext.Default.TransferMessage);
        return response?.Type is TransferMessageType.TransferAccepted;
    }

    private static List<(FileTransferInfo Info, string Path)> BuildFileList(
        IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var sources = new List<(FileTransferInfo, string)>();
        void Add(string path, string relative)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("연결된 폴더와 바로 가기 링크는 전송할 수 없습니다.");
            bool folder = (attributes & FileAttributes.Directory) != 0;
            sources.Add((new FileTransferInfo
            {
                RelativePath = relative, IsDirectory = folder, Size = folder ? 0 : new FileInfo(path).Length
            }, path));
            if (folder)
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                    Add(child, Path.Combine(relative, Path.GetFileName(child)));
        }

        foreach (var item in paths)
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(item));
            var name = Path.GetFileName(path);
            if (name.Length == 0) throw new IOException("드라이브 안에서 파일이나 폴더를 선택해 주세요.");
            Add(path, name);
        }
        return sources;
    }

    private void NotifyProgress(string transferId, string? currentFile, long sent, long total,
        TransferStatus status, DeviceInfo peer)
    {
        ProgressChanged?.Invoke(new TransferProgress
        {
            TransferId = transferId,
            CurrentFileName = currentFile,
            BytesTransferred = sent,
            TotalBytes = total,
            Status = status,
            PeerNickname = peer.Nickname, PeerDeviceId = peer.DeviceId,
            Direction = TransferDirection.Send
        });
    }

    // --- 저수준 프레임 읽기/쓰기 ---

    private static async Task SendRawAsync(QuicStream stream, byte[] data, CancellationToken cancellationToken)
    {
        var lengthBytes = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length));
        await stream.WriteAsync(lengthBytes, cancellationToken);
        await stream.WriteAsync(data, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static async Task<byte[]> ReadRawAsync(QuicStream stream, CancellationToken cancellationToken, int maxLength = 16777216)
    {
        var lengthBytes = new byte[4];
        await stream.ReadExactlyAsync(lengthBytes, cancellationToken);
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(lengthBytes));

        if (length <= 0 || length > maxLength) throw new InvalidDataException("잘못된 메시지 길이");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, cancellationToken);
        return data;
    }
}
