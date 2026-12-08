using System.Net;

namespace Rsx.Portal.Auth;

public static class NetworkRules
{
    public static bool IsInAny(IPAddress? ip, IEnumerable<string> cidrs)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var c in cidrs)
        {
            var s = c.Trim();
            if (s.Length == 0) continue;
            if (!s.Contains('/')) s += ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? "/32" : "/128";
            if (IPNetwork.TryParse(s, out var net) && net.Contains(ip)) return true;
        }
        return false;
    }
}
