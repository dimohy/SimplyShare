#!/usr/bin/env dotnet
#:property TargetFramework=net11.0-windows7.0
#:property LangVersion=14
#:property PublishAot=false
#:include src/SimplyShare/Core/UpdateBundle.cs
using System.IO.Compression;
using System.Security.Cryptography;
using SimplyShare.Core;

const string name = "SimplyShare.Release.1";
var pin = Path.GetFullPath("src/SimplyShare/Assets/ReleasePublicKey.txt");
if (args is ["verify", var directory])
{
    var result = UpdateBundle.Verify(directory, File.ReadAllText(pin));
    Console.WriteLine($"PASS signature v{result.Version} / {UpdateBundle.Files.Length} components");
    return;
}
if (args is ["package" or "check-zip", var source, var archive])
{
    var bundle = UpdateBundle.Verify(source, File.ReadAllText(pin));
    // Keep the offline README functional without including unrelated local
    // evidence, test fixtures, build records or private machine paths.
    string[] documents =
    [
        "README.md", "LICENSE", "docs/verification-v1.1.md", "image/README/logo.png",
        "image/README/devices-light.png", "image/README/devices-dark.png",
        "image/README/view-light.png", "image/README/control-dark.png",
        "image/README/quick-light.png", "image/README/request-dark.png",
        "image/README/chat-dark.png", "image/README/transfer-light.png"
    ];
    var files = UpdateBundle.Components.Select(name => (Name: name, Source: Path.Combine(source, name)))
        .Concat(documents.Select(name => (Name: name, Source: name))).ToArray();
    foreach (var file in files) UpdateBundle.RejectLink(file.Source);
    if (args[0] == "package")
    {
        using var output = ZipFile.Open(archive, ZipArchiveMode.Create);
        foreach (var file in files)
            output.CreateEntryFromFile(file.Source, file.Name, CompressionLevel.Optimal);
    }
    using var zip = ZipFile.OpenRead(archive);
    if (zip.Entries.Count != files.Length) throw new InvalidDataException("ZIP 파일의 구성 항목 수가 다릅니다.");
    foreach (var file in files)
    {
        var entry = zip.GetEntry(file.Name) ?? throw new InvalidDataException($"ZIP 파일에 {file.Name} 항목이 없습니다.");
        using var expected = File.OpenRead(file.Source);
        using var actual = entry.Open();
        if (entry.Length != expected.Length || !SHA256.HashData(expected).AsSpan().SequenceEqual(SHA256.HashData(actual)))
            throw new InvalidDataException($"ZIP 파일의 내용이 원본과 다릅니다. {file.Name}");
    }
    Console.WriteLine($"PASS ZIP v{bundle.Version} / {files.Length} files / all lengths and SHA256 hashes verified");
    return;
}
if (args is not (["init"] or ["check"] or ["sign", _]))
    throw new ArgumentException("SignRelease.cs -- check | init | sign <directory> | verify <directory> | package <directory> <zip> | check-zip <directory> <zip>");

var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
var exists = CngKey.Exists(name, provider);
if (!exists && (args[0] != "init" || File.Exists(pin)))
    throw new InvalidOperationException("기존 배포 키가 없습니다. 등록된 공개 키는 그대로 유지합니다.");

using var key = exists ? CngKey.Open(name, provider) :
    CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
    {
        Provider = provider, KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.None
    });
if (key.ExportPolicy != CngExportPolicies.None || key.KeyUsage != CngKeyUsages.Signing || key.IsMachineKey || key.IsEphemeral)
    throw new CryptographicException("사용자 전용 서명 키의 보관 정책이 맞지 않습니다.");
using var signer = new ECDsaCng(key);
var publicKey = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
if (args[0] == "init" && !File.Exists(pin))
{
    using var output = new StreamWriter(new FileStream(pin, FileMode.CreateNew, FileAccess.Write));
    output.WriteLine(publicKey);
}
if (File.ReadAllText(pin).Trim() != publicKey)
    throw new CryptographicException("공개 키가 일치하지 않습니다.");
Console.WriteLine("PASS Windows user key / persistent / signing only / non-exportable / public key matched");
if (args is ["sign", var root])
{
    var data = UpdateBundle.Describe(root);
    var signature = signer.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    using (var file = new FileStream(Path.Combine(root, UpdateBundle.Seal), FileMode.CreateNew, FileAccess.Write))
    {
        file.Write(data);
        file.Write(signature);
        file.Flush(true);
    }
    var release = UpdateBundle.Verify(root, publicKey);
    Console.WriteLine($"PASS signed and verified v{release.Version} / {UpdateBundle.Files.Length} components");
}
