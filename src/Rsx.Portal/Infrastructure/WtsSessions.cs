using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Rsx.Portal.Infrastructure;

public sealed record RdsSessionInfo(int SessionId, string State, string? ClientName);

/// <summary>Zistí RDS relácie používateľa na tomto serveri (upozornenie na prevzatie relácie z iného klienta).</summary>
public static class WtsSessions
{
    public static List<RdsSessionInfo> ForUser(string username, string? domain)
    {
        if (!OperatingSystem.IsWindows()) return new();
        try { return Query(username, domain); } catch { return new(); }
    }

    [SupportedOSPlatform("windows")]
    private static List<RdsSessionInfo> Query(string username, string? domain)
    {
        var result = new List<RdsSessionInfo>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var ppSessions, out var count)) return result;
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(ppSessions + i * size);
                var user = QueryString(si.SessionId, 5);   // WTSUserName
                if (!string.Equals(user, username, StringComparison.OrdinalIgnoreCase)) continue;
                var dom = QueryString(si.SessionId, 7);    // WTSDomainName
                if (!string.IsNullOrEmpty(domain) && !string.IsNullOrEmpty(dom) && !string.Equals(dom, domain, StringComparison.OrdinalIgnoreCase)) continue;
                var client = QueryString(si.SessionId, 10); // WTSClientName
                var state = si.State switch { 0 => "Active", 1 => "Connected", 4 => "Disconnected", _ => "Other" };
                result.Add(new RdsSessionInfo(si.SessionId, state, client));
            }
        }
        finally { WTSFreeMemory(ppSessions); }
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static string? QueryString(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); } finally { WTSFreeMemory(buf); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTS_SESSION_INFO { public int SessionId; public IntPtr pWinStationName; public int State; }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessions(IntPtr hServer, int reserved, int version, out IntPtr ppSessionInfo, out int count);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    private static extern bool WTSQuerySessionInformation(IntPtr hServer, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
}
