using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

internal static class QuicTransport
{
    private static readonly SslApplicationProtocol Protocol = new("simplyshare/2");
    private static readonly Lazy<X509Certificate2> Identity = new(CreateIdentity);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(6);
    internal static string Fingerprint => Identity.Value.GetCertHashString(HashAlgorithmName.SHA256);
    internal static bool ValidPin(string? pin) => pin is { Length: 64 } && pin.All(Uri.IsHexDigit);

    private static X509Certificate2 CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=SimplyShare", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        // Schannel requires a key container. Import without PersistKeySet for this process only.
        var pfx = certificate.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pfx, null); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    internal static ValueTask<QuicListener> ListenAsync(int port, CancellationToken token)
    {
        if (!QuicListener.IsSupported) throw new PlatformNotSupportedException("QUIC를 지원하는 Windows와 msquic.dll이 필요합니다.");
        var certificate = Identity.Value;
        return QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Any, port),
            ApplicationProtocols = [Protocol],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultStreamErrorCode = 1,
                DefaultCloseErrorCode = 0,
                MaxInboundBidirectionalStreams = 1,
                MaxInboundUnidirectionalStreams = 1,
                IdleTimeout = TimeSpan.FromMinutes(2),
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ApplicationProtocols = [Protocol],
                    ServerCertificate = certificate,
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = (_, cert, _, _) =>
                        cert is X509Certificate2 peer && peer.NotBefore <= DateTime.Now && peer.NotAfter >= DateTime.Now,
                    EnabledSslProtocols = SslProtocols.Tls13
                }
            })
        }, token);
    }

    internal static async Task<QuicConnection> ConnectAsync(DeviceInfo target, CancellationToken token)
    {
        if (!QuicConnection.IsSupported) throw new PlatformNotSupportedException("QUIC를 사용할 수 없습니다.");
        if (!ValidPin(target.CertificateHash)) throw new InvalidDataException("상대방의 SimplyShare를 업데이트해 주세요.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HandshakeTimeout);
        return await QuicConnection.ConnectAsync(new QuicClientConnectionOptions
        {
            MaxInboundUnidirectionalStreams = 1,
            RemoteEndPoint = new IPEndPoint(IPAddress.Parse(target.IpAddress), target.Port),
            DefaultStreamErrorCode = 1,
            DefaultCloseErrorCode = 0,
            IdleTimeout = TimeSpan.FromMinutes(2),
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [Protocol],
                TargetHost = "SimplyShare",
                ClientCertificates = new X509CertificateCollection { Identity.Value },
                EnabledSslProtocols = SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is X509Certificate2 peer && peer.NotBefore <= DateTime.Now && peer.NotAfter >= DateTime.Now &&
                    string.Equals(peer.GetCertHashString(HashAlgorithmName.SHA256), target.CertificateHash, StringComparison.OrdinalIgnoreCase)
            }
        }, deadline.Token);
    }
}
