using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace SimplyShare.Core;

/// <summary>배포 파일의 이름과 순서는 프로토콜에 고정한다. 상대가 보낸 경로는 사용하지 않는다.</summary>
internal sealed class UpdateBundle
{
    internal const string Protocol = "SimplyShare/win-x64/bundle/1";
    internal const string Seal = "SimplyShare.ssu";
    internal const string Executable = "SimplyShare.exe";
    internal static readonly string[] Files =
    [
        "Duxel.Core.ThirdPartyNotices.txt", "Duxel.LICENSE.txt", "Duxel.NOTICE.txt",
        "FluentSystemIcons-Filled.ttf", "FluentSystemIcons-LICENSE.txt", "FluentSystemIcons-Regular.ttf",
        "freetype.dll", "msquic.dll", Executable
    ];
    internal static readonly string[] Components = [.. Files, Seal];
    private const int SignatureBytes = 64, LengthBytes = sizeof(long), EntryBytes = LengthBytes + SHA256.HashSizeInBytes;
    private const long MaxBytes = 128L * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "SimplyShare/win-x64/bundle/1\0"u8;
    private static int HeaderBytes => Magic.Length + 3 * sizeof(int);
    private static int PayloadBytes => HeaderBytes + Files.Length * EntryBytes;
    internal static int SealBytes => PayloadBytes + SignatureBytes;
    internal byte[] SignedData { get; }
    internal Version Version { get; }
    internal long Length(int index) => BinaryPrimitives.ReadInt64LittleEndian(SignedData.AsSpan(HeaderBytes + index * EntryBytes));

    private UpdateBundle(byte[] bytes)
    {
        SignedData = bytes;
        var version = bytes.AsSpan(Magic.Length);
        Version = new Version(BinaryPrimitives.ReadInt32LittleEndian(version), BinaryPrimitives.ReadInt32LittleEndian(version[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(version[8..]));
        long remaining = MaxBytes;
        for (int i = 0; i < Files.Length; i++)
        {
            long size = Length(i);
            if (size <= 0 || size > remaining) throw new InvalidDataException("배포 파일 크기가 올바르지 않습니다.");
            remaining -= size;
        }
    }

    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("연결된 경로는 업데이트할 수 없습니다.");
    }

    internal static byte[] Describe(string folder)
    {
        RejectLink(folder);
        var data = new byte[PayloadBytes];
        Magic.CopyTo(data);
        var executable = Path.Combine(folder, Executable);
        RejectLink(executable);
        var info = FileVersionInfo.GetVersionInfo(executable);
        if (info.ProductName != "SimplyShare" || info.FilePrivatePart != 0)
            throw new InvalidDataException("SimplyShare 배포 버전을 확인할 수 없습니다.");
        var version = data.AsSpan(Magic.Length);
        BinaryPrimitives.WriteInt32LittleEndian(version, info.FileMajorPart);
        BinaryPrimitives.WriteInt32LittleEndian(version[4..], info.FileMinorPart);
        BinaryPrimitives.WriteInt32LittleEndian(version[8..], info.FileBuildPart);
        for (int i = 0; i < Files.Length; i++)
        {
            string file = Path.Combine(folder, Files[i]);
            RejectLink(file);
            using var stream = File.OpenRead(file);
            var entry = data.AsSpan(HeaderBytes + i * EntryBytes, EntryBytes);
            BinaryPrimitives.WriteInt64LittleEndian(entry, stream.Length);
            SHA256.HashData(stream, entry[LengthBytes..]);
        }
        return data;
    }

    private static string EmbeddedPublicKey()
    {
        using var reader = new StreamReader(typeof(UpdateBundle).Assembly.GetManifestResourceStream("ReleasePublicKey.txt")
            ?? throw new CryptographicException("배포 공개 키를 찾을 수 없습니다."));
        return reader.ReadToEnd();
    }

    internal static UpdateBundle Authenticate(byte[] data, string? publicKey = null)
    {
        if (data.Length != SealBytes || !data.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("올바른 SimplyShare 업데이트가 아닙니다.");
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey ?? EmbeddedPublicKey()), out _);
        if (!verifier.VerifyData(data.AsSpan(0, PayloadBytes), data.AsSpan(PayloadBytes),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new InvalidDataException("배포 서명을 확인할 수 없습니다.");
        return new UpdateBundle(data);
    }

    internal static UpdateBundle Verify(string folder, string? publicKey = null)
    {
        var path = Path.Combine(folder, Seal);
        RejectLink(path);
        using var input = File.OpenRead(path);
        if (input.Length != SealBytes) throw new InvalidDataException("배포 서명 크기가 올바르지 않습니다.");
        byte[] data = new byte[SealBytes];
        input.ReadExactly(data);
        var result = Authenticate(data, publicKey);
        if (!Describe(folder).AsSpan().SequenceEqual(data.AsSpan(0, PayloadBytes)))
            throw new InvalidDataException("배포본과 일치하지 않는 파일이 있습니다.");
        return result;
    }

    internal void RequireUpgrade(Version current, string advertised)
    {
        if (Version <= current || Version.ToString() != advertised)
            throw new InvalidDataException("알려진 새 버전과 배포본 버전이 일치하지 않습니다.");
    }
}
