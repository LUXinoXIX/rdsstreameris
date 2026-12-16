using System.DirectoryServices.Protocols;
using System.Net;
using Microsoft.Extensions.Options;
using Rsx.Portal.Apps;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Auth;

/// <summary>Používateľ alebo skupina nájdená v AD (pre výber v administrácii).</summary>
public sealed record DirectoryEntry(AssignmentKind Kind, string Name, string? Sid, string? DisplayName, string? Detail);

/// <summary>Prihlasovacie údaje, ktorými sa portál pýta AD (údaje prihláseného admina z pamäte portálu).</summary>
/// <param name="BindName">Meno, s ktorým sa podarilo prihlásenie cez LDAP (napr. UPN); ak je známe, použije sa na pripojenie.</param>
public sealed record DirectoryCredential(string User, string? Domain, string Password, string? BindName = null);

/// <summary>Používateľ z AD so všetkými skupinami (pre prehľad prístupov).</summary>
public sealed record DirectoryUser(DirectoryEntry Entry, AccessSubject Subject, IReadOnlyList<DirectoryEntry> Groups);

public sealed class DirectoryException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Vyhľadávanie používateľov a skupín v AD pre priraďovanie aplikácií.</summary>
public interface IDirectory
{
    Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct);
    /// <summary>Dohľadá SID k priradeniam, ktoré ho nemajú. Vráti názvy, ktoré sa v AD nenašli.</summary>
    Task<IReadOnlyList<string>> ResolveAsync(IReadOnlyList<AppAssignment> assignments, DirectoryCredential cred, CancellationToken ct);
    Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct);
}

/// <summary>Active Directory cez LDAP. Pýta sa s údajmi prihláseného admina, servisný účet netreba.</summary>
public sealed class AdDirectory(IOptions<PortalOptions> options, ILogger<AdDirectory> log) : IDirectory
{
    private const int MaxResults = 30;
    private const string SecurityGroup = "(groupType:1.2.840.113556.1.4.803:=2147483648)";
    private const string Person = "(&(objectCategory=person)(objectClass=user))";
    private static readonly string[] Attrs = { "sAMAccountName", "displayName", "cn", "objectSid", "objectClass", "userPrincipalName", "description" };

    public Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct) => Run<IReadOnlyList<DirectoryEntry>>(() =>
    {
        var q = LdapPasswordVerifier.Escape(StripDomain(query));
        if (q.Length == 0) return Array.Empty<DirectoryEntry>();
        using var conn = Connect(cred);
        var filter = $"(&(|{Person}(&(objectCategory=group){SecurityGroup}))" +
                     $"(|(sAMAccountName={q}*)(cn={q}*)(displayName={q}*)(givenName={q}*)(sn={q}*)(userPrincipalName={q}*)))";
        return Search(conn, BaseDn(conn), filter, MaxResults).Select(ToEntry).OfType<DirectoryEntry>()
            .OrderBy(e => e.Kind).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }, ct);

    public Task<IReadOnlyList<string>> ResolveAsync(IReadOnlyList<AppAssignment> assignments, DirectoryCredential cred, CancellationToken ct) => Run<IReadOnlyList<string>>(() =>
    {
        var missing = assignments.Where(a => a.Sid == null).ToList();
        if (missing.Count == 0) return Array.Empty<string>();
        using var conn = Connect(cred);
        var baseDn = BaseDn(conn);
        var unresolved = new List<string>();
        foreach (var a in missing)
        {
            var category = a.Kind == AssignmentKind.Group ? "(objectCategory=group)" : Person;
            var e = Search(conn, baseDn, $"(&{category}(sAMAccountName={LdapPasswordVerifier.Escape(a.Name)}))", 2).Select(ToEntry).FirstOrDefault();
            if (e?.Sid == null) { unresolved.Add(a.Name); continue; }
            a.Name = e.Name;
            a.Sid = e.Sid;
            a.DisplayName ??= e.DisplayName;
        }
        return unresolved;
    }, ct);

    public Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct) => Run<DirectoryUser?>(() =>
    {
        account = account.Trim();
        if (account.Length == 0) return null;
        using var conn = Connect(cred);
        var baseDn = BaseDn(conn);
        var filter = account.Contains('@')
            ? $"(&{Person}(userPrincipalName={LdapPasswordVerifier.Escape(account)}))"
            : $"(&{Person}(sAMAccountName={LdapPasswordVerifier.Escape(StripDomain(account))}))";
        var u = Search(conn, baseDn, filter, 2).FirstOrDefault();
        var entry = u == null ? null : ToEntry(u);
        if (u == null || entry == null) return null;
        var sids = TokenGroups(conn, u.DistinguishedName);
        var groups = GroupsBySid(conn, baseDn, sids);
        var names = groups.Select(g => g.Name).ToList();
        var o = options.Value;
        bool isAdmin = names.Any(g => o.AdminGroups.Contains(g, StringComparer.OrdinalIgnoreCase));
        var domain = cred.Domain ?? o.DefaultDomain;
        var subject = new AccessSubject(domain != null ? $"{domain}\\{entry.Name}" : entry.Name, entry.Name, entry.Sid, names, sids, isAdmin);
        return new DirectoryUser(entry, subject, groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList());
    }, ct);

    /// <summary>Spustí dotaz mimo vlákna požiadavky a chyby LDAP prevedie na zrozumiteľnú hlášku.</summary>
    private Task<T> Run<T>(Func<T> work, CancellationToken ct) => Task.Run(() =>
    {
        try { return work(); }
        catch (Exception ex) when (ex is LdapException or DirectoryOperationException or PlatformNotSupportedException)
        {
            log.LogWarning(ex, "Dotaz do AD zlyhal");
            throw new DirectoryException("Active Directory nie je dostupné: " + ex.Message, ex);
        }
    }, ct);

    /// <summary>Všetky bezpečnostné skupiny používateľa (vnorené aj primárna) z vypočítaného atribútu tokenGroups.</summary>
    private static List<string> TokenGroups(LdapConnection conn, string userDn)
    {
        var r = (SearchResponse)conn.SendRequest(new SearchRequest(userDn, "(objectClass=*)", SearchScope.Base, "tokenGroups"));
        var list = new List<string>();
        if (r.Entries.Count == 0 || !r.Entries[0].Attributes.Contains("tokenGroups")) return list;
        foreach (var v in r.Entries[0].Attributes["tokenGroups"].GetValues(typeof(byte[])))
            if (v is byte[] b) { try { list.Add(Sid.ToText(b)); } catch (ArgumentException) { } }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private List<DirectoryEntry> GroupsBySid(LdapConnection conn, string baseDn, List<string> sids)
    {
        var result = new List<DirectoryEntry>();
        foreach (var chunk in sids.Where(AppAccess.IsSid).Chunk(40))
        {
            var filter = "(|" + string.Concat(chunk.Select(s => $"(objectSid={Sid.ToLdapFilter(s)})")) + ")";
            result.AddRange(Search(conn, baseDn, filter, 1000).Select(ToEntry).OfType<DirectoryEntry>());
        }
        return result;
    }

    private static List<SearchResultEntry> Search(LdapConnection conn, string baseDn, string filter, int limit)
    {
        var req = new SearchRequest(baseDn, filter, SearchScope.Subtree, Attrs) { SizeLimit = limit };
        SearchResponse r;
        try { r = (SearchResponse)conn.SendRequest(req); }
        catch (DirectoryOperationException ex) when (ex.Response is SearchResponse partial && ex.Response.ResultCode == ResultCode.SizeLimitExceeded)
        {
            r = partial; // viac výsledkov ako limit: stačí prvých pár
        }
        return r.Entries.Cast<SearchResultEntry>().ToList();
    }

    private static DirectoryEntry? ToEntry(SearchResultEntry e)
    {
        var name = Attr(e, "sAMAccountName");
        if (string.IsNullOrEmpty(name)) return null;
        bool isGroup = e.Attributes.Contains("objectClass") &&
            e.Attributes["objectClass"].GetValues(typeof(string)).Cast<string>().Any(c => string.Equals(c, "group", StringComparison.OrdinalIgnoreCase));
        var display = Attr(e, "displayName") ?? Attr(e, "cn");
        var detail = isGroup ? Attr(e, "description") : Attr(e, "userPrincipalName");
        return new DirectoryEntry(isGroup ? AssignmentKind.Group : AssignmentKind.User, name, Sid.FromAttribute(e, "objectSid"),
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
                var bindName = !string.IsNullOrWhiteSpace(cred.BindName) ? cred.BindName
                    : !string.IsNullOrWhiteSpace(l.UpnSuffix) ? $"{cred.User}@{l.UpnSuffix}"
                    : !string.IsNullOrWhiteSpace(cred.Domain) ? $"{cred.Domain}\\{cred.User}" : cred.User;
                conn.Bind(new NetworkCredential(bindName, cred.Password));
            }
            else
            {
                // Windows: Kerberos/NTLM s podpisom a šifrovaním (port 389 bez SSL to radič domény vyžaduje).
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
        catch
        {
            conn.Dispose();
            throw;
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
            yield return new DirectoryEntry(AssignmentKind.User, u.Username, null, null, null);
        foreach (var g in o.DemoUsers.SelectMany(u => u.Groups).Concat(o.AdminGroups).Distinct(StringComparer.OrdinalIgnoreCase))
            yield return new DirectoryEntry(AssignmentKind.Group, g, null, null, null);
    }

    public Task<IReadOnlyList<DirectoryEntry>> SearchAsync(string query, DirectoryCredential cred, CancellationToken ct)
    {
        query = query.Trim();
        return Task.FromResult<IReadOnlyList<DirectoryEntry>>(All()
            .Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Kind).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).Take(30).ToList());
    }

    public Task<IReadOnlyList<string>> ResolveAsync(IReadOnlyList<AppAssignment> assignments, DirectoryCredential cred, CancellationToken ct)
    {
        var all = All().ToList();
        return Task.FromResult<IReadOnlyList<string>>(assignments
            .Where(a => a.Sid == null && !all.Any(e => e.Kind == a.Kind && string.Equals(e.Name, a.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(a => a.Name).ToList());
    }

    public Task<DirectoryUser?> LookupUserAsync(string account, DirectoryCredential cred, CancellationToken ct)
    {
        var o = options.Value;
        var name = account.Trim();
        name = name[(name.LastIndexOf('\\') + 1)..];
        var u = o.DemoUsers.FirstOrDefault(x => string.Equals(x.Username, name, StringComparison.OrdinalIgnoreCase));
        if (u == null) return Task.FromResult<DirectoryUser?>(null);
        bool isAdmin = u.Groups.Any(g => o.AdminGroups.Contains(g, StringComparer.OrdinalIgnoreCase));
        var subject = new AccessSubject(u.Username, u.Username, null, u.Groups, Array.Empty<string>(), isAdmin);
        var groups = u.Groups.Select(g => new DirectoryEntry(AssignmentKind.Group, g, null, null, null)).ToList();
        return Task.FromResult<DirectoryUser?>(new DirectoryUser(new DirectoryEntry(AssignmentKind.User, u.Username, null, null, null), subject, groups));
    }
}
