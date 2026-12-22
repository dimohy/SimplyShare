using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using SimplyShare.Models;

namespace SimplyShare.Core.Transfer;

internal static class PeerInvite
{
    private const string Prefix = "SS2-";
    internal const int MaxLength = 4096;

    internal static string Create(AppSettings settings, string address)
    {
        var peer = new DeviceInfo
        {
            DeviceId = settings.DeviceId,
            Nickname = settings.Nickname,
            IpAddress = address,
            Port = settings.TransferPort,
            CertificateHash = QuicTransport.Fingerprint
        };
        return Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(peer, AppJsonContext.Default.DeviceInfo));
    }

    internal static DeviceInfo? Parse(string code, AppSettings local)
    {
        code = code.Trim();
        if (code.Length > MaxLength || !code.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var peer = JsonSerializer.Deserialize(Convert.FromBase64String(code[Prefix.Length..]), AppJsonContext.Default.DeviceInfo);
            if (peer == null || peer.DeviceId is not { Length: >= 6 and <= 128 } || peer.DeviceId == local.DeviceId ||
                !peer.DeviceId.All(char.IsAsciiLetterOrDigit) || string.IsNullOrWhiteSpace(peer.Nickname) ||
                peer.Nickname.Length > 128 || peer.Nickname.Any(char.IsControl) ||
                peer.Port is < 1 or > 65535 || !QuicTransport.ValidPin(peer.CertificateHash) ||
                !IPAddress.TryParse(peer.IpAddress, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                ip.Equals(IPAddress.Any) || ip.GetAddressBytes()[0] >= 224 ||
                !NetworkRangeFilter.IsInRange(ip.ToString(), local.NetworkRanges)) return null;
            return peer with { IpAddress = ip.ToString(), IsOnline = true, LastSeen = DateTime.UtcNow };
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }
}
