using System.Buffers;
using System.Buffers.Binary;
using System.Net.Quic;
using SimplyShare.Core.Crypto;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

/// <summary>한 번의 파일 전송에 필요한 버퍼 두 개를 모든 파일과 조각에서 재사용합니다.</summary>
internal sealed class TransferChunks(QuicStream stream, CryptoService crypto) : IDisposable
{
    private const int Header = sizeof(int);
    private const int ProgressIntervalMs = 50;
    private readonly byte[] _plain = ArrayPool<byte>.Shared.Rent(NetworkDefaults.FileChunkSize);
    private readonly byte[] _packet = ArrayPool<byte>.Shared.Rent(Header + crypto.GetEncryptedLength(NetworkDefaults.FileChunkSize));
    internal static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(30);
    private CancellationTokenSource? _deadline;
    private long _nextProgress;

    // A single timer for the transfer. Large files have no total duration limit.
    internal CancellationToken Renew(CancellationToken lifetime)
    {
        _deadline ??= CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _deadline.CancelAfter(InactivityTimeout);
        return _deadline.Token;
    }

    internal bool ReportProgress(long done, long total)
    {
        long now = Environment.TickCount64;
        if (now < _nextProgress && done != total) return false;
        _nextProgress = now + ProgressIntervalMs;
        return true;
    }

    internal async ValueTask<int> SendAsync(Stream input, long remaining, CancellationToken ct)
    {
        ct = Renew(ct);
        int count = (int)Math.Min(remaining, NetworkDefaults.FileChunkSize);
        await input.ReadExactlyAsync(_plain.AsMemory(0, count), ct);
        int size = crypto.GetEncryptedLength(count);
        BinaryPrimitives.WriteInt32BigEndian(_packet, size);
        crypto.EncryptToBuffer(_plain.AsSpan(0, count), _packet.AsSpan(Header, size));
        await stream.WriteAsync(_packet.AsMemory(0, Header + size), ct);
        return count;
    }

    internal async ValueTask<int> ReceiveAsync(Stream output, long remaining, CancellationToken ct)
    {
        ct = Renew(ct);
        await stream.ReadExactlyAsync(_packet.AsMemory(0, Header), ct);
        int size = BinaryPrimitives.ReadInt32BigEndian(_packet);
        if (size <= crypto.GetEncryptedLength(0) || size > crypto.GetEncryptedLength((int)Math.Min(remaining, NetworkDefaults.FileChunkSize)))
            throw new InvalidDataException("파일 조각의 크기가 올바르지 않습니다.");
        await stream.ReadExactlyAsync(_packet.AsMemory(0, size), ct);
        int count = crypto.DecryptToBuffer(_packet.AsSpan(0, size), _plain);
        await output.WriteAsync(_plain.AsMemory(0, count), ct);
        return count;
    }

    public void Dispose()
    {
        _deadline?.Dispose();
        ArrayPool<byte>.Shared.Return(_plain, clearArray: true);
        ArrayPool<byte>.Shared.Return(_packet);
    }
}
