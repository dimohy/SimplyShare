using System.Net;
using System.Net.Quic;
using System.Text;
using System.Text.Json;
using System.Buffers.Binary;
using System.Buffers;
using SimplyShare.Core.Crypto;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

/// <summary>
/// 1:1 지속 QUIC 채팅 연결 — 양방향 암호화 텍스트 통신.
/// 채팅과 입력은 양방향 스트림으로, 화면은 방향별 독립 스트림으로 전송한다.
/// </summary>
public sealed class ChatConnection : IDisposable
{
    private static readonly ArrayPool<byte> BufferPool = ArrayPool<byte>.Shared;

    private enum ChatFrameKind : byte
    {
        TransferRequestJson = 1,
        InputEventBinary = 2,
        InputEventBatchBinary = 3,
        Screen = 4
    }

    private const int MaxEncryptedFrame = 16 * 1024 * 1024;
    internal event Action<ScreenSignal, ScreenFrame?>? ScreenReceived;
    internal event Action<ScreenPointer?>? PointerReceived;
    private long _screenBytes, _videoCount;

    internal Task SendPointerAsync(ScreenPointer? position, CancellationToken token)
    {
        var packet = new byte[position == null ? 2 : 6];
        packet[0] = (byte)ChatFrameKind.Screen;
        packet[1] = (byte)ScreenSignal.Pointer;
        if (position is { } point)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), point.X);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), point.Y);
        }
        Interlocked.Add(ref _screenBytes, packet.Length);
        return SendFrameAsync(packet, token);
    }
    internal long VideoCount => Interlocked.Read(ref _videoCount);
    private const int VideoHeader = 6;
    private readonly ScreenBuffers _decoded = new();

    internal Task SendVideoAsync(int width, int height, byte[] compressed, CancellationToken token)
    {
        var packet = new byte[VideoHeader + compressed.Length];
        packet[0] = (byte)ChatFrameKind.Screen;
        packet[1] = (byte)ScreenSignal.Video;
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), checked((ushort)width));
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), checked((ushort)height));
        compressed.CopyTo(packet, VideoHeader);
        Interlocked.Increment(ref _videoCount);
        Interlocked.Add(ref _screenBytes, packet.Length);
        return SendFrameAsync(packet, token);
    }

    private void ReadVideo(ReadOnlySpan<byte> packet, ref MediaTransform? decoder, CancellationToken token)
    {
        if (packet.Length <= VideoHeader) throw new InvalidDataException("영상 패킷이 잘렸습니다.");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        decoder ??= new MediaTransform(false, width, height);
        if (decoder.Width != width || decoder.Height != height) throw new InvalidDataException("영상 해상도가 바뀌었습니다.");
        var pixels = decoder.Convert(packet[VideoHeader..], token);
        if (pixels.Length == 0) throw new InvalidDataException("영상 복원이 지연되었습니다.");
        var frame = Nv12Pixels.Decode(pixels, decoder.StorageWidth, decoder.StorageHeight, width, height, _decoded);
        ScreenReceived?.Invoke(ScreenSignal.Frame, frame);
    }
    internal long ScreenBytes => Interlocked.Read(ref _screenBytes);

    internal Task SendScreenAsync(ScreenSignal signal, ScreenFrame? frame, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var packet = frame?.Encode() ?? new byte[2];
        packet[0] = (byte)ChatFrameKind.Screen;
        packet[1] = (byte)signal;
        if (frame != null) Interlocked.Add(ref _screenBytes, packet.Length);
        return SendFrameAsync(packet, cancellationToken);
    }

    private readonly QuicConnection _client;
    private readonly QuicStream _stream;
    private readonly CryptoService _crypto;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private int _disposed;
    private readonly SemaphoreSlim _screenWriteLock = new(1, 1);
    private QuicStream? _screenOutput;

    /// <summary>상대방 장치 ID</summary>
    public string PeerDeviceId { get; }

    internal string PeerCertificateHash { get; }
    internal string PeerAddress { get; }

    /// <summary>상대방 닉네임</summary>
    public string PeerNickname { get; }

    /// <summary>연결 상태</summary>
    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && !_cts.IsCancellationRequested;

    /// <summary>텍스트 수신 이벤트 (senderNickname, senderDeviceId, text)</summary>
    public event Action<string, string, string>? TextReceived;

    /// <summary>클립보드 텍스트 수신 이벤트 (senderNickname, senderDeviceId, text)</summary>
    public event Action<string, string, string>? ClipboardTextReceived;

    /// <summary>상대방이 채팅창 종료를 요청함</summary>
    public event Action? ChatCloseRequested;

    /// <summary>내 채팅창 종료 요청에 대한 응답 (true=수락, false=거부)</summary>
    public event Action<bool>? ChatCloseResponded;

    /// <summary>원격 입력 이벤트 수신</summary>
    public event Action<InputEvent>? InputEventReceived;

    /// <summary>원격 제어 즉시 종료 신호 수신</summary>
    public event Action<ushort?>? RemoteControlStopReceived;

    /// <summary>채팅 설정 수신</summary>
    public event Action<ChatConfig>? ChatConfigReceived;

    /// <summary>공유 기능 동의 상태 수신</summary>
    public event Action<SharePreferences>? SharePreferencesReceived;

    /// <summary>연결 끊김 이벤트</summary>
    public event Action? Disconnected;

    internal ChatConnection(
        QuicConnection client,
        QuicStream stream,
        CryptoService crypto,
        string peerDeviceId,
        string peerNickname)
    {
        _client = client;
        _stream = stream;
        _crypto = crypto;
        PeerDeviceId = peerDeviceId;
        PeerCertificateHash = client.RemoteCertificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256)
            ?? throw new InvalidDataException("상대 기기의 인증서가 없습니다.");
        PeerAddress = client.RemoteEndPoint.Address.ToString();
        PeerNickname = peerNickname;
    }

    /// <summary>수신 루프 시작 (백그라운드)</summary>
    public void StartReceiveLoop()
    {
        var token = _cts.Token;
        _ = ReceiveScreensAsync(token);
        _ = ReceiveLoopAsync(_stream, false, token);
    }

    private async Task ReceiveScreensAsync(CancellationToken token)
    {
        try
        {
            await using var input = await _client.AcceptInboundStreamAsync(token);
            await ReceiveLoopAsync(input, true, token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
            {
                AppLogger.Log(nameof(ChatConnection), ex.Message);
                Dispose();
            }
        }
    }

    /// <summary>암호화된 텍스트 전송</summary>
    public async Task SendTextAsync(
        string text,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.Text,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TextContent = text,
            TotalSize = Encoding.UTF8.GetByteCount(text)
        };

        await SendRequestAsync(request, cancellationToken);
    }

    public Task SendClipboardTextAsync(
        string clipboardText,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.ClipboardText,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TextContent = clipboardText,
            TotalSize = Encoding.UTF8.GetByteCount(clipboardText)
        };

        return SendRequestAsync(request, cancellationToken);
    }

    public Task SendInputEventAsync(
        InputEvent inputEvent,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        _ = senderNickname;
        _ = senderDeviceId;
        _ = senderPort;

        var frame = new byte[1 + 1 + 4 + 4 + 4];
        frame[0] = (byte)ChatFrameKind.InputEventBinary;
        frame[1] = (byte)inputEvent.Kind;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2, 4), inputEvent.Arg1);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(6, 4), inputEvent.Arg2);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(10, 4), inputEvent.Arg3);
        return SendFrameAsync(frame, cancellationToken);
    }

    public Task SendInputEventsAsync(
        IReadOnlyList<InputEvent> inputEvents,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        _ = senderNickname;
        _ = senderDeviceId;
        _ = senderPort;

        if (inputEvents.Count <= 0)
            return Task.CompletedTask;

        if (inputEvents.Count == 1)
            return SendInputEventAsync(inputEvents[0], senderNickname, senderDeviceId, senderPort, cancellationToken);

        var count = inputEvents.Count > byte.MaxValue ? byte.MaxValue : inputEvents.Count;
        var frame = new byte[1 + 1 + (count * (1 + 4 + 4 + 4))];
        frame[0] = (byte)ChatFrameKind.InputEventBatchBinary;
        frame[1] = (byte)count;

        var offset = 2;
        for (var i = 0; i < count; i++)
        {
            var inputEvent = inputEvents[i];
            frame[offset] = (byte)inputEvent.Kind;
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(offset + 1, 4), inputEvent.Arg1);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(offset + 5, 4), inputEvent.Arg2);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(offset + 9, 4), inputEvent.Arg3);
            offset += 13;
        }

        return SendFrameAsync(frame, cancellationToken);
    }

    public Task SendChatConfigAsync(
        ChatConfig config,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var jsonPayload = JsonSerializer.Serialize(config, AppJsonContext.Default.ChatConfig);

        var request = new TransferRequest
        {
            Type = TransferType.ChatConfig,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TextContent = jsonPayload,
            TotalSize = Encoding.UTF8.GetByteCount(jsonPayload)
        };

        return SendRequestAsync(request, cancellationToken);
    }

    public async Task SendChatCloseRequestAsync(
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = TransferType.ChatCloseRequest,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TotalSize = 0
        };

        await SendRequestAsync(request, cancellationToken);
        _stream.CompleteWrites();
        await _stream.WritesClosed.WaitAsync(cancellationToken);
    }

    public Task SendChatCloseResponseAsync(
        bool accepted,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var request = new TransferRequest
        {
            Type = accepted ? TransferType.ChatCloseAccept : TransferType.ChatCloseReject,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TotalSize = 0
        };

        return SendRequestAsync(request, cancellationToken);
    }

    public Task SendRemoteControlStopAsync(
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default,
        ushort? boundaryPosition = null)
    {
        var request = new TransferRequest
        {
            Type = TransferType.RemoteControlStop,
            BoundaryPosition = boundaryPosition,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TotalSize = 0
        };

        return SendRequestAsync(request, cancellationToken);
    }

    public Task SendSharePreferencesAsync(
        SharePreferences preferences,
        string senderNickname,
        string senderDeviceId,
        int senderPort,
        CancellationToken cancellationToken = default)
    {
        var jsonPayload = JsonSerializer.Serialize(preferences, AppJsonContext.Default.SharePreferences);

        var request = new TransferRequest
        {
            Type = TransferType.SharePreferences,
            SenderNickname = senderNickname,
            SenderDeviceId = senderDeviceId,
            SenderPort = senderPort,
            TextContent = jsonPayload,
            TotalSize = Encoding.UTF8.GetByteCount(jsonPayload)
        };

        return SendRequestAsync(request, cancellationToken);
    }

    private async Task SendRequestAsync(TransferRequest request, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(request, AppJsonContext.Default.TransferRequest);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var frame = new byte[1 + jsonBytes.Length];
        frame[0] = (byte)ChatFrameKind.TransferRequestJson;
        Buffer.BlockCopy(jsonBytes, 0, frame, 1, jsonBytes.Length);
        await SendFrameAsync(frame, cancellationToken);
    }

    private async Task SendFrameAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var encryptedLength = _crypto.GetEncryptedLength(frame.Length);
        var encryptedBuffer = BufferPool.Rent(encryptedLength);

        try
        {
            _crypto.EncryptToBuffer(frame, encryptedBuffer.AsSpan(0, encryptedLength));

            bool screen = frame[0] == (byte)ChatFrameKind.Screen;
            var gate = screen ? _screenWriteLock : _writeLock;
            await gate.WaitAsync(cancellationToken);
            try
            {
                // Never interrupt a packet between its length and body on a shared stream.
                cancellationToken.ThrowIfCancellationRequested();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var output = screen
                        ? _screenOutput ??= await _client.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, deadline.Token)
                        : _stream;
                    await SendRawAsync(output, encryptedBuffer.AsMemory(0, encryptedLength), deadline.Token);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            BufferPool.Return(encryptedBuffer);
        }
    }

    private async Task ReceiveLoopAsync(QuicStream input, bool screen, CancellationToken cancellationToken)
    {
        MediaTransform? decoder = null;
        bool videoDisabled = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var encrypted = await ReadRawPooledAsync(input, cancellationToken);
                var encryptedBuffer = encrypted.Buffer;
                var encryptedLength = encrypted.Length;

                var decryptedLength = _crypto.GetDecryptedLength(encryptedLength);
                var decryptedBuffer = BufferPool.Rent(decryptedLength);

                try
                {
                    _ = _crypto.DecryptToBuffer(
                        encryptedBuffer.AsSpan(0, encryptedLength),
                        decryptedBuffer.AsSpan(0, decryptedLength));
                }
                catch
                {
                    BufferPool.Return(decryptedBuffer, clearArray: true);
                    throw;
                }
                finally
                {
                    BufferPool.Return(encryptedBuffer);
                }

                var decrypted = decryptedBuffer.AsSpan(0, decryptedLength);

                try
                {
                    if (decrypted.Length < 1)
                        continue;

                    var frameKind = (ChatFrameKind)decrypted[0];
                    if (screen != (frameKind == ChatFrameKind.Screen))
                        throw new InvalidDataException("메시지 종류와 QUIC 스트림이 일치하지 않습니다.");
                    switch (frameKind)
                    {
                        case ChatFrameKind.TransferRequestJson:
                            {
                                var requestPayload = Encoding.UTF8.GetString(decrypted[1..]);
                                var request = JsonSerializer.Deserialize(requestPayload, AppJsonContext.Default.TransferRequest);
                                if (request is null)
                                    break;

                                switch (request.Type)
                                {
                                    case TransferType.Text when request.TextContent is not null:
                                        TextReceived?.Invoke(request.SenderNickname, request.SenderDeviceId, request.TextContent);
                                        break;
                                    case TransferType.ClipboardText when request.TextContent is not null:
                                        ClipboardTextReceived?.Invoke(request.SenderNickname, request.SenderDeviceId, request.TextContent);
                                        break;
                                    case TransferType.ChatCloseRequest:
                                        ChatCloseRequested?.Invoke();
                                        break;
                                    case TransferType.ChatCloseAccept:
                                        ChatCloseResponded?.Invoke(true);
                                        break;
                                    case TransferType.ChatCloseReject:
                                        ChatCloseResponded?.Invoke(false);
                                        break;
                                    case TransferType.RemoteControlStop:
                                        RemoteControlStopReceived?.Invoke(request.BoundaryPosition);
                                        break;
                                    case TransferType.ChatConfig when request.TextContent is not null:
                                        {
                                            var config = JsonSerializer.Deserialize(request.TextContent, AppJsonContext.Default.ChatConfig);
                                            if (config is not null)
                                                ChatConfigReceived?.Invoke(config);
                                            break;
                                        }
                                    case TransferType.SharePreferences when request.TextContent is not null:
                                        {
                                            var preferences = JsonSerializer.Deserialize(request.TextContent, AppJsonContext.Default.SharePreferences);
                                            if (preferences is not null)
                                                SharePreferencesReceived?.Invoke(preferences);
                                            break;
                                        }
                                    default:
                                        break;
                                }

                                break;
                            }
                        case ChatFrameKind.Screen:
                            if (decrypted.Length < 2) throw new InvalidDataException();
                            var signal = (ScreenSignal)decrypted[1];
                            if (signal == ScreenSignal.Stop)
                            {
                                decoder?.Dispose();
                                decoder = null;
                            }
                            if (signal == ScreenSignal.Pointer)
                            {
                                if (decrypted.Length is not (2 or 6)) throw new InvalidDataException("포인터 좌표가 올바르지 않습니다.");
                                PointerReceived?.Invoke(decrypted.Length == 2 ? null : new ScreenPointer(
                                    BinaryPrimitives.ReadUInt16LittleEndian(decrypted[2..]), BinaryPrimitives.ReadUInt16LittleEndian(decrypted[4..])));
                            }
                            else if (signal == ScreenSignal.Video)
                            {
                                if (videoDisabled || ScreenReceived == null) break;
                                try { ReadVideo(decrypted, ref decoder, cancellationToken); }
                                catch (Exception ex) when (MediaTransform.Unavailable(ex))
                                {
                                    AppLogger.Log(nameof(ChatConnection), $"H.264 복원 실패, 무손실 전송 요청: {ex.Message}");
                                    decoder?.Dispose();
                                    decoder = null;
                                    videoDisabled = true;
                                    await SendScreenAsync(ScreenSignal.VideoDisabled, null, cancellationToken);
                                }
                            }
                            else if (signal is ScreenSignal.Frame or ScreenSignal.Patch)
                                ScreenReceived?.Invoke(signal, ScreenFrame.Decode(decrypted, signal == ScreenSignal.Patch, _decoded));
                            else if (decrypted.Length == 2)
                            {
                                ScreenReceived?.Invoke(signal, null);
                                if (signal == ScreenSignal.Stop) _decoded.Clear();
                            }
                            break;
                        case ChatFrameKind.InputEventBinary:
                            {
                                if (decrypted.Length < 14)
                                    break;

                                var inputEvent = new InputEvent
                                {
                                    Kind = (InputEventKind)decrypted[1],
                                    Arg1 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(2, 4)),
                                    Arg2 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(6, 4)),
                                    Arg3 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(10, 4))
                                };

                                InputEventReceived?.Invoke(inputEvent);
                                break;
                            }
                        case ChatFrameKind.InputEventBatchBinary:
                            {
                                if (decrypted.Length < 2)
                                    break;

                                var count = decrypted[1];
                                var expectedLength = 2 + (count * 13);
                                if (count == 0 || decrypted.Length < expectedLength)
                                    break;

                                var offset = 2;
                                for (var i = 0; i < count; i++)
                                {
                                    var inputEvent = new InputEvent
                                    {
                                        Kind = (InputEventKind)decrypted[offset],
                                        Arg1 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(offset + 1, 4)),
                                        Arg2 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(offset + 5, 4)),
                                        Arg3 = BinaryPrimitives.ReadInt32LittleEndian(decrypted.Slice(offset + 9, 4))
                                    };

                                    InputEventReceived?.Invoke(inputEvent);
                                    offset += 13;
                                }

                                break;
                            }
                        default:
                            // 알 수 없는 프레임 타입은 무시
                            break;
                    }
                }
                finally
                {
                    BufferPool.Return(decryptedBuffer, clearArray: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 정상 종료
        }
        catch (EndOfStreamException) { }
        catch (Exception ex)
        {
            AppLogger.Log("ChatConnection", $"수신 루프 예외 ({PeerNickname}): {ex.Message}");
        }
        finally
        {
            decoder?.Dispose();
            if (screen) _decoded.Clear();
            Dispose();
            if (!screen)
            {
                AppLogger.Trace(nameof(ChatConnection), "기기 연결 종료");
                Disconnected?.Invoke();
            }
        }
    }

    // --- 저수준 프레임 읽기/쓰기 (4B 길이 프리픽스) ---

    private static async Task SendRawAsync(QuicStream output, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var lengthBytes = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(data.Length));
        await output.WriteAsync(lengthBytes, cancellationToken);
        await output.WriteAsync(data, cancellationToken);
        await output.FlushAsync(cancellationToken);
    }

    private readonly record struct PooledBuffer(byte[] Buffer, int Length);

    private async Task<PooledBuffer> ReadRawPooledAsync(QuicStream input, CancellationToken cancellationToken)
    {
        var lengthBytes = new byte[4];
        await input.ReadExactlyAsync(lengthBytes, cancellationToken);
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(lengthBytes));

        if (length < _crypto.GetEncryptedLength(1) || length > MaxEncryptedFrame)
            throw new InvalidDataException("채팅 메시지 길이가 올바르지 않습니다.");
        var data = BufferPool.Rent(length);
        try
        {
            await input.ReadExactlyAsync(data.AsMemory(0, length), cancellationToken);
            return new PooledBuffer(data, length);
        }
        catch
        {
            BufferPool.Return(data);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _cts.Cancel();
        _cts.Dispose();
        // Pending senders release the semaphore after the socket closes.
        _crypto.Dispose();
        _screenOutput?.Dispose();
        _stream.Dispose();
        _client.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
