using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Rsx.Portal.Auth;

public enum RadiusResult { Accept, Reject, Challenge, Timeout, Error }

/// <summary>
/// Minimalistický RADIUS klient (RFC 2865, PAP) s atribútom Message-Authenticator (RFC 3579 / ochrana BlastRADIUS).
/// </summary>
public sealed class RadiusClient(ILogger<RadiusClient> log)
{
    public async Task<RadiusResult> AuthenticateAsync(string server, int port, string secret, string username, string password,
        string nasIdentifier, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(server, ct);
            var ip = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
            using var udp = new UdpClient(ip.AddressFamily);
            var id = (byte)RandomNumberGenerator.GetInt32(256);
            var authenticator = RandomNumberGenerator.GetBytes(16);
            var packet = BuildAccessRequest(id, authenticator, secret, username, password, nasIdentifier);
            await udp.SendAsync(packet, new IPEndPoint(ip, port), ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            while (true)
            {
                UdpReceiveResult res;
                try { res = await udp.ReceiveAsync(cts.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return RadiusResult.Timeout; }
                var data = res.Buffer;
                if (data.Length < 20 || data[1] != id) continue;
                if (!VerifyResponse(data, authenticator, secret)) { log.LogWarning("RADIUS: neplatný Response Authenticator"); return RadiusResult.Error; }
                return data[0] switch
                {
                    2 => RadiusResult.Accept,
                    3 => RadiusResult.Reject,
                    11 => RadiusResult.Challenge,
                    _ => RadiusResult.Error
                };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "RADIUS požiadavka zlyhala");
            return RadiusResult.Error;
        }
    }

    internal static byte[] BuildAccessRequest(byte id, byte[] authenticator, string secret, string username, string password, string nasId)
    {
        var attrs = new List<byte>();
        void Add(byte type, byte[] value)
        {
            if (value.Length > 253) throw new ArgumentException("RADIUS atribút je príliš dlhý.");
            attrs.Add(type); attrs.Add((byte)(value.Length + 2)); attrs.AddRange(value);
        }
        Add(1, Encoding.UTF8.GetBytes(username));                              // User-Name
        Add(2, HidePassword(Encoding.UTF8.GetBytes(password), secret, authenticator)); // User-Password
        Add(32, Encoding.UTF8.GetBytes(nasId));                                // NAS-Identifier
        Add(61, new byte[] { 0, 0, 0, 5 });                                     // NAS-Port-Type = Virtual
        int maOffset = attrs.Count + 2;
        Add(80, new byte[16]);                                                  // Message-Authenticator (vyplní sa nižšie)

        var packet = new byte[20 + attrs.Count];
        packet[0] = 1; packet[1] = id;
        packet[2] = (byte)(packet.Length >> 8); packet[3] = (byte)packet.Length;
        authenticator.CopyTo(packet, 4);
        attrs.CopyTo(packet, 20);
        var mac = HMACMD5.HashData(Encoding.UTF8.GetBytes(secret), packet);
        mac.CopyTo(packet, 20 + maOffset);
        return packet;
    }

    internal static byte[] HidePassword(byte[] pwd, string secret, byte[] authenticator)
    {
        int len = Math.Max(16, (pwd.Length + 15) / 16 * 16);
        if (len > 128) throw new ArgumentException("Heslo je príliš dlhé pre RADIUS.");
        var padded = new byte[len];
        pwd.CopyTo(padded, 0);
        var result = new byte[len];
        var s = Encoding.UTF8.GetBytes(secret);
        byte[] prev = authenticator;
        for (int i = 0; i < len; i += 16)
        {
            var b = MD5.HashData(s.Concat(prev).ToArray());
            for (int j = 0; j < 16; j++) result[i + j] = (byte)(padded[i + j] ^ b[j]);
            prev = result.AsSpan(i, 16).ToArray();
        }
        return result;
    }

    private static bool VerifyResponse(byte[] data, byte[] requestAuth, string secret)
    {
        int len = (data[2] << 8) | data[3];
        if (len > data.Length) return false;
        var buf = new byte[len];
        Array.Copy(data, buf, len);
        var respAuth = buf.AsSpan(4, 16).ToArray();
        requestAuth.CopyTo(buf, 4);
        var expected = MD5.HashData(buf.Concat(Encoding.UTF8.GetBytes(secret)).ToArray());
        return CryptographicOperations.FixedTimeEquals(expected, respAuth);
    }
}
