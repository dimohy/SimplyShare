using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace SimplyShare.Core.Transfer;

// Patches are ordered after a full image on the same reliable QUIC stream.
internal sealed record ScreenFrame(int Width, int Height, byte[] Pixels, int X = -1, int Y = -1)
{
    internal const int MaxWidth = 1280;
    internal const int MaxHeight = 800;
    private const int FullHeader = 6, PatchHeader = 10;
    internal bool IsPatch => X >= 0;
    internal int Stride => Width * Channels;
    private const int Channels = 4;

    internal int Length => Stride * Height;

    internal ScreenFrame? ChangesFrom(ScreenFrame? previous, bool patches, byte[]? scratch = null)
    {
        if (previous == null || previous.Width != Width || previous.Height != Height) return this;
        int first = Pixels.AsSpan().CommonPrefixLength(previous.Pixels);
        if (first == Pixels.Length) return null;
        if (!patches) return this;
        int firstRow = first / Stride, bottom = Height;
        while (bottom > firstRow + 1)
        {
            int offset = (bottom - 1) * Stride;
            if (!Pixels.AsSpan(offset, Stride).SequenceEqual(previous.Pixels.AsSpan(offset, Stride))) break;
            bottom--;
        }

        // Narrow the dirty rectangle. Once a column is dirty, never compare it again.
        int left = first % Stride / Channels, right = left + 1;
        const int block = 16;
        for (int row = firstRow; row < bottom && (left > 0 || right < Width); row++)
        {
            var pixels = Pixels.AsSpan(row * Stride, Stride);
            var old = previous.Pixels.AsSpan(row * Stride, Stride);
            if (left != 0) left = pixels[..(left * Channels)].CommonPrefixLength(old) / Channels;
            for (int end = Width; end > right; end -= block)
            {
                int start = Math.Max(right, end - block);
                int blockBytes = (end - start) * Channels;
                if (!pixels.Slice(start * Channels, blockBytes).SequenceEqual(old.Slice(start * Channels, blockBytes)))
                {
                    right = end;
                    break;
                }
            }
        }
        int rowBytes = (right - left) * Channels;
        int length = rowBytes * (bottom - firstRow);
        var delta = scratch?.Length >= length ? scratch : GC.AllocateUninitializedArray<byte>(length);
        for (int row = firstRow; row < bottom; row++)
        {
            int source = row * Stride + left * Channels;
            Xor(Pixels.AsSpan(source, rowBytes), previous.Pixels.AsSpan(source, rowBytes),
                delta.AsSpan((row - firstRow) * rowBytes, rowBytes));
        }
        return new(right - left, bottom - firstRow, delta, left, firstRow);
    }

    // A large rectangle can span many untouched pixels. Encode those as zeros.
    private static void Xor(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> result)
    {
        int i = 0;
        for (; i <= left.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            (new Vector<byte>(left[i..]) ^ new Vector<byte>(right[i..])).CopyTo(result[i..]);
        for (; i < left.Length; i++) result[i] = (byte)(left[i] ^ right[i]);
    }

    internal void ApplyTo(ScreenFrame canvas)
    {
        if (X < 0 || Y < 0 || Width > canvas.Width - X || Height > canvas.Height - Y || Length > Pixels.Length)
            throw new InvalidDataException("변경 영역이 원본 화면을 벗어났습니다.");
        for (int row = 0; row < Height; row++)
        {
            var patch = Pixels.AsSpan(row * Stride, Stride);
            var destination = canvas.Pixels.AsSpan((row + Y) * canvas.Stride + X * Channels, Stride);
            Xor(patch, destination, patch);
            patch.CopyTo(destination);
        }
    }

    internal byte[] Encode()
    {
        int count = ByteCount(Width, Height);
        if (Pixels.Length < count || !IsPatch && Pixels.Length != count)
            throw new InvalidDataException("화면 데이터 크기가 맞지 않습니다.");

        var scratch = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(count));
        try
        {
            if (!BrotliEncoder.TryCompress(Pixels.AsSpan(0, count), scratch, out int size, quality: 1, window: 22))
                throw new InvalidDataException("화면을 압축할 수 없습니다.");
            int header = IsPatch ? PatchHeader : FullHeader;
            var packet = new byte[header + size];
            if (IsPatch)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), checked((ushort)X));
                BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(8), checked((ushort)Y));
            }
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(2), (ushort)Width);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)Height);
            scratch.AsSpan(0, size).CopyTo(packet.AsSpan(header));
            return packet;
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    internal static ScreenFrame Decode(ReadOnlySpan<byte> packet, bool patch = false, ScreenBuffers? buffers = null)
    {
        int header = patch ? PatchHeader : FullHeader;
        if (packet.Length <= header) throw new InvalidDataException("화면 데이터가 잘렸습니다.");
        int width = BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]);
        int count = ByteCount(width, height);
        var pixels = buffers?.Next(count, patch) ?? GC.AllocateUninitializedArray<byte>(count);
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(packet[header..], pixels.AsSpan(0, count), out var read, out var written) != System.Buffers.OperationStatus.Done
            || written != count || read != packet.Length - header)
            throw new InvalidDataException("화면 데이터가 올바르지 않습니다.");
        return patch ? new(width, height, pixels, BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]),
            BinaryPrimitives.ReadUInt16LittleEndian(packet[8..])) : new(width, height, pixels);
    }

    private static int ByteCount(int width, int height)
        => width is > 0 and <= MaxWidth && height is > 0 and <= MaxHeight
            ? width * height * Channels : throw new InvalidDataException("화면 크기가 허용 범위를 벗어났습니다.");
}

internal enum ScreenSignal : byte { Available = 1, Request, Cancel, Decline, Frame, Stop, SupportsPatches, Patch, SupportsVideo, Video, VideoDisabled, SupportsControl, SupportsViewer, Pointer, EndViewing }

internal readonly record struct ScreenPointer(ushort X, ushort Y);
