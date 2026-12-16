using System.DirectoryServices.Protocols;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Rsx.Portal.Apps;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Auth;

/// <summary>Používateľ alebo skupina nájdená v AD (pre výber v administrácii).</summary>
public sealed record DirectoryEntry(AssignmentKind Kind, string Name, string? Sid, string? DisplayName, string? Detail);

/// <summary>Prihlasovacie údaje, ktorými sa portál pýta AD (údaje prihláseného admina z pamäte portálu).</summary>
public sealed record DirectoryCredential(string User, string? Domain, string Password);

public sealed record DirectoryUser(DirectoryEntry Entry, AccessSubject Subject, IReadOnlyList<DirectoryEntry> Groups);

public sealed class DirectoryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Vyhľadávanie používateľov a skupín v AD pre priraďovanie aplikácií.</summary>
public interface IDirectory
{
    Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct);
    Task<DirectoryEntry?> ResolveAsync(AssignmentKind kind, string name, DirectoryCredential cred, CancellationToken ct);
    Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct);
}

public static partial class SidUtil
{
    [GeneratedRegex(@"^S-1-\d+(-\d+)*$", RegexOptions.IgnoreCase)]
    private static partial Regex SidRegex();

    public static bool IsValid(string? sid) => sid != null && SidRegex().IsMatch(sid);

    /// <summary>Binárny SID (objectSid, tokenGroups) → "S-1-5-21-…".</summary>
    public static string ToSidString(byte[] b)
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
        if (!IsValid(sid)) throw new ArgumentException("Neplatný SID.", nameof(sid));
        var parts = sid.Split('-');
        var subs = parts.Skip(3).Select(uint.Parse).ToArray();
        var b = new byte[8 + 4 * subs.Length];
        b[0] = byte.Parse(parts[1]);
        b[1] = (byte)subs.Length;
        long authority = long.Parse(parts[2]);
        for (int i = 7; i >= 2; i--) { b[i] = (byte)(authority & 0xFF); authority >>= 8; }
        for (int i = 0; i < subs.Length; i++) BitConverter.GetBytes(subs[i]).CopyTo(b, 8 + 4 * i);
        return b;
    }

    /// <summary>SID ako hodnota do LDAP filtra (escapované bajty), napr. (objectSid=\01\05…).</summary>
    public static string ToLdapFilterValue(string sid) => string.Concat(ToBytes(sid).Select(x => $"\\{x:x2}"));

    public static string? FromAttribute(SearchResultEntry e, string name)
    {
        if (!e.Attributes.Contains(name) || e.Attributes[name].Count == 0) return null;
        var v = e.Attributes[name].GetValues(typeof(byte[]));
        return v.Length > 0 && v[0] is byte[] b ? ToSidString(b) : null;
    }
}

/// <summary>Active Directory cez LDAP. Pýta sa s údajmi prihláseného admina, servisný účet netreba.</summary>
public sealed class AdDirectory(IOptions<PortalOptions> options, ILogger<AdDirectory> log) : IDirectory
{
    private const int MaxResults = 30;
    private const string SecurityGroup = "(groupType:1.2.840.113556.1.4.803:=2147483648)";
    private static readonly string[] Attrs = { "sAMAccountName", "displayName", "cn", "objectSid", "objectClass", "userPrincipalName", "description" };

    public Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct) => Task.Run<IReadOnlyList<DirectoryEntry>>(() =>
    {
        var q = LdapPasswordVerifier.Escape(StripDomain(query));
        if (q.Length == 0) return Array.Empty<DirectoryEntry>();
        using var conn = Connect(cred);
        var baseDn = BaseDn(conn);
        var filter = $"(&(|(&(objectCategory=person)(objectClass=user))(&(objectCategory=group){SecurityGroup}))" +
                     $"(|(sAMAccountName={q}*)(cn={q}*)(displayName={q}*)(givenName={q}*)(sn={q}*)(userPrincipalName={q}*)))";
        return Search(conn, baseDn, filter, MaxResults).Select(ToEntry).Where(e => e != null).Select(e => e!)
            .OrderBy(e => e.Kind).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    public Task<DirectoryEntry?> ResolveAsync(AssignmentKind kind, string name, DirectoryCredential cred, CancellationToken ct) => Task.Run<DirectoryEntry?>(() =>
    {
        var n = LdapPasswordVerifier.Escape(StripDomain(name));
        if (n.Length == 0) return null;
        using var conn = Connect(cred);
        var category = kind == AssignmentKind.Group ? "(objectCategory=group)" : "(&(objectCategory=person)(objectClass=user))";
        var e = Search(conn, BaseDn(conn), $"(&{category}(sAMAccountName={n}))", 2).FirstOrDefault();
        return e == null ? null : ToEntry(e);
    }, ct);

    public Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct) => Task.Run<DirectoryUser?>(() =>
    {
        account = account.Trim();
        if (account.Length == 0) return null;
        using var conn = Connect(cred);
        var baseDn = BaseDn(conn);
        var filter = account.Contains('@')
            ? $"(&(objectCategory=person)(objectClass=user)(userPrincipalName={LdapPasswordVerifier.Escape(account)}))"
            : $"(&(objectCategory=person)(objectClass=user)(sAMAccountName={LdapPasswordVerifier.Escape(StripDomain(account))}))";
        var u = Search(conn, baseDn, filter, 2).FirstOrDefault();
        if (u == null) return null;
        var entry = ToEntry(u)!;
        var sids = TokenGroups(conn, u.DistinguishedName);
        var groups = GroupsBySid(conn, baseDn, sids);
        var names = groups.Select(g => g.Name).ToList();
        var o = options.Value;
        bool isAdmin = names.Any(g => o.AdminGroups.Contains(g, StringComparer.OrdinalIgnoreCase));
        var domain = cred.Domain ?? o.DefaultDomain;
        var subject = new AccessSubject(domain != null ? $"{domain}\\{entry.Name}" : entry.Name, entry.Name, entry.Sid, names, sids, isAdmin);
        return new DirectoryUser(entry, subject, groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }, ct);

    /// <summary>Všetky bezpečnostné skupiny používateľa (vnorené aj primárna) z vypočítaného atribútu tokenGroups.</summary>
    internal static List<string> TokenGroups(LdapConnection conn, string userDn)
    {
        var r = (SearchResponse)conn.SendRequest(new SearchRequest(userDn, "(objectClass=*)", SearchScope.Base, "tokenGroups"));
        var list = new List<string>();
        if (r.Entries.Count == 0 || !r.Entries[0].Attributes.Contains("tokenGroups")) return list;
        foreach (var v in r.Entries[0].Attributes["tokenGroups"].GetValues(typeof(byte[])))
            if (v is byte[] b) list.Add(SidUtil.ToSidString(b));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<DirectoryEntry> GroupsBySid(LdapConnection conn, string baseDn, List<string> sids)
    {
        var result = new List<DirectoryEntry>();
        foreach (var chunk in sids.Chunk(40))
        {
            var filter = "(|" + string.Concat(chunk.Select(s => $"(objectSid={SidUtil.ToLdapFilterValue(s)})")) + ")";
            result.AddRange(Search(conn, baseDn, filter, 1000).Select(ToEntry).Where(e => e != null).Select(e => e!));
        }
        return result;
    }

    private IEnumerable<SearchResultEntry> Search(LdapConnection conn, string baseDn, string filter, int limit)
    {
        var req = new SearchRequest(baseDn, filter, SearchScope.Subtree, Attrs) { SizeLimit = limit };
        SearchResponse r;
        try { r = (SearchResponse)conn.SendRequest(req); }
        catch (DirectoryOperationException ex) when (ex.Response is SearchResponse partial && ex.Response.ResultCode == ResultCode.SizeLimitExceeded)
        {
            r = partial;
        }
        return r.Entries.Cast<SearchResultEntry>().ToList();
    }

    private static DirectoryEntry? ToEntry(SearchResultEntry e)
    {
        var name = Attr(e, "sAMAccountName");
        if (string.IsNullOrEmpty(name)) return null;
        bool isGroup = e.Attributes.Contains("objectClass") &&
            e.Attributes["objectClass"].GetValues(typeof(string)).Cast<string>().Any(c => string.Equals(c, "group", StringComparison.OrdinalIgnoreCase));
        string? sid = null;
        try { sid = SidUtil.FromAttribute(e, "objectSid"); } catch (ArgumentException) { }
        var display = Attr(e, "displayName") ?? Attr(e, "cn");
        var detail = isGroup ? Attr(e, "description") : Attr(e, "userPrincipalName");
        return new DirectoryEntry(isGroup ? AssignmentKind.Group : AssignmentKind.User, name, sid,
            string.Equals(display, name, StringComparison.OrdinalIgnoreCase) ? null : display, detail);
    }

    private LdapConnection Connect(DirectoryCredential cred)
    {
        var o = options.Value;
        var l = o.Ldap;
        bool ldapMode = string.Equals(o.AuthProvider, "Ldap", StringComparison.OrdinalIgnoreCase);
        bool explicitServer = !string.IsNullOrWhiteSpace(l.Server);
        if (ldapMode && !explicitServer) throw new DirectoryException("LDAP server nie je nastavený.");
        // Bez nastaveného servera: doména z DefaultDomain (ak je to DNS meno), inak doména tohto servera.
        string? server = explicitServer ? l.Server : (o.DefaultDomain?.Contains('.') == true ? o.DefaultDomain : null);
        int port = explicitServer ? l.Port : 389;
        bool ssl = explicitServer && l.UseSsl;

        var conn = new LdapConnection(new LdapDirectoryIdentifier(server, port));
        try
        {
            conn.SessionOptions.ProtocolVersion = 3;
            conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            conn.Timeout = TimeSpan.FromSeconds(15);
            if (ssl)
            {
                conn.SessionOptions.SecureSocketLayer = true;
                if (l.IgnoreCertificateErrors) conn.SessionOptions.VerifyServerCertificate = (_, _) => true;
            }
            if (ldapMode)
            {
                conn.AuthType = AuthType.Basic;
                var bindName = !string.IsNullOrWhiteSpace(l.UpnSuffix) ? $"{cred.User}@{l.UpnSuffix}"
                    : !string.IsNullOrWhiteSpace(cred.Domain) ? $"{cred.Domain}\\{cred.User}" : cred.User;
                conn.Bind(new NetworkCredential(bindName, cred.Password));
            }
            else
            {
                conn.AuthType = AuthType.Negotiate;
                if (!ssl && OperatingSystem.IsWindows())
                {
                    conn.SessionOptions.Signing = true;
                    conn.SessionOptions.Sealing = true;
                }
                conn.Bind(new NetworkCredential(cred.User, cred.Password, cred.Domain ?? ""));
            }
            return conn;
        }
        catch (Exception ex) when (ex is LdapException or DirectoryOperationException or PlatformNotSupportedException)
        {
            conn.Dispose();
            log.LogWarning(ex, "Pripojenie k AD pre vyhľadávanie zlyhalo");
            throw new DirectoryException("Active Directory nie je dostupné: " + ex.Message, ex);
        }
    }

    private string BaseDn(LdapConnection conn)
    {
        var configured = options.Value.Ldap.BaseDn;
        if (!string.IsNullOrWhiteSpace(configured)) return configured;
        var r = (SearchResponse)conn.SendRequest(new SearchRequest("", "(objectClass=*)", SearchScope.Base, "defaultNamingContext"));
        var dn = r.Entries.Count > 0 ? Attr(r.Entries[0], "defaultNamingContext") : null;
        return dn ?? throw new DirectoryException("Nepodarilo sa zistiť koreň domény (defaultNamingContext). Nastavte Ldap.BaseDn.");
    }

    private static string StripDomain(string s)
    {
        s = s.Trim();
        var bs = s.LastIndexOf('\\');
        return bs >= 0 ? s[(bs + 1)..] : s;
    }

    private static string? Attr(SearchResultEntry e, string name) =>
        e.Attributes.Contains(name) && e.Attributes[name].Count > 0 ? e.Attributes[name][0]?.ToString() : null;
}

/// <summary>Demo režim: používatelia a skupiny z config.json (DemoUsers), bez SID.</summary>
public sealed class DemoDirectory(IOptions<PortalOptions> options) : IDirectory
{
    private IEnumerable<DirectoryEntry> All()
    {
        var o = options.Value;
        foreach (var u in o.DemoUsers)
            yield return new DirectoryEntry(AssignmentKind.User, u.Username, null, u.DisplayName, null);
        foreach (var g in o.DemoUsers.SelectMany(u => u.Groups).Concat(o.AdminGroups).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new DirectoryEntry(AssignmentKind.Group, g, null, null, null);
    }

    public Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct)
    {
        query = query.Trim();
        return Task.FromResult<IReadOnlyList<DirectoryEntry>>(All()
            .Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || (e.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderBy(e => e.Kind).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).Take(30).ToList());
    }

    public Task<DirectoryEntry?> ResolveAsync(AssignmentKind kind, string name, DirectoryCredential cred, CancellationToken ct) =>
        Task.FromResult(All().FirstOrDefault(e => e.Kind == kind && string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)));

    public Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct)
    {
        var o = options.Value;
        var u = o.DemoUsers.FirstOrDefault(x => string.Equals(x.Username, account.Trim(), StringComparison.OrdinalIgnoreCase));
        if (u == null) return Task.FromResult<DirectoryUser?>(null);
        bool isAdmin = u.Groups.Any(g => o.AdminGroups.Contains(g, StringComparer.OrdinalIgnoreCase));
        var subject = new AccessSubject(u.Username, u.Username, null, u.Groups, Array.Empty<string>(), isAdmin);
        var groups = u.Groups.Select(g => new DirectoryEntry(AssignmentKind.Group, g, null, null, null)).ToList();
        return Task.FromResult<DirectoryUser?>(new DirectoryUser(new DirectoryEntry(AssignmentKind.User, u.Username, null, u.DisplayName, null), subject, groups));
    }
}
