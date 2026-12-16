using System.DirectoryServices.Protocols;
using System.Text;

namespace Rsx.Portal.Auth;

/// <summary>Prevod SID medzi binárnym tvarom z AD a textom "S-1-5-21-…" (bez závislosti na Windows API).</summary>
public static class Sid
{
    /// <summary>Binárny SID (objectSid, tokenGroups) → "S-1-5-21-…".</summary>
    public static string ToText(byte[] b)
    {
        if (b.Length < 8) throw new ArgumentException("Neplatný SID.");
        int count = b[1];
        if (b.Length < 8 + 4 * count) throw new ArgumentException("Neplatný SID.");
        long authority = 0;
        for (int i = 2; i < 8; i++) authority = (authority << 8) | b[i];
        var sb = new StringBuilder($"S-{b[0]}-{authority}");
        for (int i = 0; i < count; i++) sb.Append('-').Append(BitConverter.ToUInt32(b, 8 + 4 * i));
        return sb.ToString();
    }

    /// <summary>"S-1-5-21-…" → binárny SID.</summary>
    public static byte[] ToBytes(string sid)
    {
        if (!Apps.AppAccess.IsSid(sid)) throw new ArgumentException("Neplatný SID.", nameof(sid));
        var parts = sid.Split('-');
        var subs = parts.Skip(3).Select(uint.Parse).ToArray();
        if (subs.Length > 15) throw new ArgumentException("Neplatný SID.", nameof(sid));
        var b = new byte[8 + 4 * subs.Length];
        b[0] = byte.Parse(parts[1]);
        b[1] = (byte)subs.Length;
        long authority = long.Parse(parts[2]);
        for (int i = 7; i >= 2; i--) { b[i] = (byte)(authority & 0xFF); authority >>= 8; }
        for (int i = 0; i < subs.Length; i++) BitConverter.GetBytes(subs[i]).CopyTo(b, 8 + 4 * i);
        return b;
    }

    /// <summary>SID ako hodnota do LDAP filtra (escapované bajty), napr. (objectSid=\01\05…).</summary>
    public static string ToLdapFilter(string sid) => string.Concat(ToBytes(sid).Select(x => $"\\{x:x2}"));

    /// <summary>SID z atribútu LDAP záznamu, alebo null (chýba alebo je poškodený).</summary>
    public static string? FromAttribute(SearchResultEntry e, string name)
    {
        try
        {
            if (!e.Attributes.Contains(name) || e.Attributes[name].Count == 0) return null;
            var v = e.Attributes[name].GetValues(typeof(byte[]));
            return v.Length > 0 && v[0] is byte[] b ? ToText(b) : null;
        }
        catch (ArgumentException) { return null; }
    }
}
