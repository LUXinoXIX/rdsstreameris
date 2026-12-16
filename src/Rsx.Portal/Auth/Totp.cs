using System.Security.Cryptography;
using System.Text;

namespace Rsx.Portal.Auth;

/// <summary>TOTP podľa RFC 6238 (HMAC-SHA1, 6 číslic, 30 s) – kompatibilné s Microsoft/Google Authenticator.</summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static string Compute(byte[] secret, long counter, int digits = Digits)
    {
        Span<byte> msg = stackalloc byte[8];
        for (int i = 7; i >= 0; i--) { msg[i] = (byte)(counter & 0xff); counter >>= 8; }
        var hash = HMACSHA1.HashData(secret, msg);
        int offset = hash[^1] & 0x0f;
        int bin = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        int mod = (int)Math.Pow(10, digits);
        return (bin % mod).ToString().PadLeft(digits, '0');
    }

    /// <summary>Overí kód; vráti použitý krok (na ochranu pred opakovaným použitím) alebo null.</summary>
    public static long? Verify(byte[] secret, string code, DateTimeOffset now, int driftSteps)
    {
        code = new string(code.Where(char.IsDigit).ToArray());
        if (code.Length != Digits) return null;
        long counter = now.ToUnixTimeSeconds() / StepSeconds;
        for (int d = -driftSteps; d <= driftSteps; d++)
        {
            var expected = Compute(secret, counter + d);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(code)))
                return counter + d;
        }
        return null;
    }

    public static string OtpAuthUri(string issuer, string account, byte[] secret) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={Base32Encode(secret)}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    public static string Base32Encode(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0) sb.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }
}
