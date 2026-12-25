using System.ComponentModel;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Extensions.Options;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Auth;

public sealed record UserIdentity(
    string Username,      // normalizované meno na zobrazenie a audit (napr. EXAMPLE\jan.novak)
    string DisplayName,
    string RdpUsername,   // meno pre RDP prihlásenie
    string? RdpDomain,
    IReadOnlyList<string> Groups,
    string? GivenName = null); // krstné meno do pozdravu; null = pozdrav bez mena

public enum PasswordStatus { Ok, Invalid, Expired, MustChange, Locked, Disabled, Error }

public sealed record PasswordResult(PasswordStatus Status, UserIdentity? User = null, string? Message = null);

public interface IPasswordVerifier
{
    string Name { get; }
    Task<PasswordResult> VerifyAsync(string username, string password, CancellationToken ct);
    /// <summary>Zmena (aj expirovaného) hesla. Vráti null pri úspechu, inak chybovú hlášku.</summary>
    Task<string?> ChangePasswordAsync(string username, string oldPassword, string newPassword, CancellationToken ct);
}

public static class UserNameParser
{
    /// <summary>Rozloží "DOMENA\meno", "meno@domena.sk" alebo "meno".</summary>
    public static (string User, string? Domain, bool IsUpn) Parse(string input, string? defaultDomain)
    {
        input = input.Trim();
        var bs = input.IndexOf('\\');
        if (bs > 0) return (input[(bs + 1)..], input[..bs], false);
        if (input.Contains('@')) return (input, null, true);
        return (input, string.IsNullOrWhiteSpace(defaultDomain) ? null : defaultDomain, false);
    }

    public static string? CleanGivenName(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    /// <summary>Krátky názov skupiny: "EXAMPLE\APP-Word" → "APP-Word", "CN=APP-Word,OU=..." → "APP-Word".</summary>
    public static string ShortGroupName(string g)
    {
        var bs = g.LastIndexOf('\\');
        if (bs >= 0) g = g[(bs + 1)..];
        if (g.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))
        {
            var comma = g.IndexOf(',');
            g = comma > 0 ? g[3..comma] : g[3..];
        }
        return g;
    }
}

/// <summary>
/// Overenie cez Windows (LogonUser). Na serveri v doméne overí AD účet a skupiny z tokenu
/// (vrátane vnorených); mimo domény lokálne účty – vhodné na test.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsPasswordVerifier(IOptions<PortalOptions> options, ILogger<WindowsPasswordVerifier> log) : IPasswordVerifier
{
    public string Name => "Windows";

    public async Task<PasswordResult> VerifyAsync(string username, string password, CancellationToken ct)
    {
        var (user, domain, isUpn) = UserNameParser.Parse(username, options.Value.DefaultDomain);
        if (!Native.LogonUser(user, isUpn ? null : (domain ?? "."), password, Native.LOGON32_LOGON_NETWORK, Native.LOGON32_PROVIDER_DEFAULT, out var token))
        {
            int err = Marshal.GetLastWin32Error();
            var status = err switch
            {
                1326 => PasswordStatus.Invalid,
                1330 => PasswordStatus.Expired,
                1907 => PasswordStatus.MustChange,
                1909 => PasswordStatus.Locked,
                1331 => PasswordStatus.Disabled,
                1793 => PasswordStatus.Disabled,
                _ => PasswordStatus.Error
            };
            if (status == PasswordStatus.Error) log.LogWarning("LogonUser zlyhal s chybou {Error}: {Message}", err, new Win32Exception(err).Message);
            return new PasswordResult(status, Message: status == PasswordStatus.Error ? new Win32Exception(err).Message : null);
        }

        try
        {
            using var identity = new WindowsIdentity(token);
            var groups = new List<string>();
            foreach (var sid in identity.Groups ?? new IdentityReferenceCollection())
            {
                try { groups.Add(UserNameParser.ShortGroupName(sid.Translate(typeof(NTAccount)).Value)); }
                catch (IdentityNotMappedException) { }
            }
            var full = identity.Name; // DOMENA\meno
            var bs = full.IndexOf('\\');
            var samDomain = bs > 0 ? full[..bs] : domain;
            var sam = bs > 0 ? full[(bs + 1)..] : user;
            var givenName = await GivenNameAsync(identity.User?.Value, sam, samDomain, password, ct);
            return new PasswordResult(PasswordStatus.Ok,
                new UserIdentity(full, sam, sam, samDomain, groups.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), givenName));
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    private static readonly TimeSpan GivenNameTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Krstné meno z AD (givenName) do pozdravu. Prihlásenie na ňom nezávisí: lokálny účet, nevyplnené
    /// meno, chyba alebo pomalé AD vrátia null.
    /// </summary>
    private async Task<string?> GivenNameAsync(string? sid, string sam, string? domain, string password, CancellationToken ct)
    {
        if (sid == null || string.IsNullOrEmpty(domain) || string.Equals(domain, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            // WaitAsync: pripojenie k nedostupnému radiču môže trvať dlhšie než Timeout spojenia.
            return await Task.Run(() => ReadGivenName(sid, sam, domain, password), ct).WaitAsync(GivenNameTimeout, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Krstné meno sa z AD nepodarilo načítať, pozdrav bude bez mena: {Message}", ex.Message);
            return null;
        }
    }

    private static string? ReadGivenName(string sid, string sam, string domain, string password)
    {
        // Radič domény tohto servera; Kerberos/NTLM s podpisom a šifrovaním (port 389 bez SSL to vyžaduje).
        using var conn = new LdapConnection(new LdapDirectoryIdentifier((string?)null, 389));
        conn.SessionOptions.ProtocolVersion = 3;
        conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        conn.SessionOptions.Signing = true;
        conn.SessionOptions.Sealing = true;
        conn.AuthType = AuthType.Negotiate;
        conn.Timeout = GivenNameTimeout;
        conn.Bind(new NetworkCredential(sam, password, domain));
        // Podľa SID, nie podľa mena: rovnaké prihlasovacie meno môže existovať aj v inej doméne.
        var r = (SearchResponse)conn.SendRequest(new SearchRequest($"<SID={sid}>", "(objectClass=*)", SearchScope.Base, "givenName"));
        return r.Entries.Count > 0 ? UserNameParser.CleanGivenName(LdapPasswordVerifier.Attr(r.Entries[0], "givenName")) : null;
    }

    public Task<string?> ChangePasswordAsync(string username, string oldPassword, string newPassword, CancellationToken ct)
    {
        var (user, domain, isUpn) = UserNameParser.Parse(username, options.Value.DefaultDomain);
        if (isUpn)
        {
            var at = user.IndexOf('@');
            domain = user[(at + 1)..];
            user = user[..at];
        }
        int rc = Native.NetUserChangePassword(domain, user, oldPassword, newPassword);
        return Task.FromResult<string?>(rc switch
        {
            0 => null,
            86 => "Pôvodné heslo nie je správne.",
            2245 => "Nové heslo nespĺňa pravidlá zložitosti alebo histórie hesiel.",
            5 => "Zmena hesla nie je povolená.",
            _ => new Win32Exception(rc).Message
        });
    }

    private static class Native
    {
        public const int LOGON32_LOGON_NETWORK = 3;
        public const int LOGON32_PROVIDER_DEFAULT = 0;

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool LogonUser(string user, string? domain, string password, int logonType, int provider, out IntPtr token);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        public static extern int NetUserChangePassword(string? domain, string user, string oldPassword, string newPassword);
    }
}

/// <summary>Overenie priamo proti AD cez LDAP(S) – keď portál nebeží na serveri v doméne.</summary>
public sealed class LdapPasswordVerifier(IOptions<PortalOptions> options, ILogger<LdapPasswordVerifier> log) : IPasswordVerifier
{
    public string Name => "Ldap";

    public Task<PasswordResult> VerifyAsync(string username, string password, CancellationToken ct)
    {
        var o = options.Value.Ldap;
        if (string.IsNullOrWhiteSpace(o.Server)) return Task.FromResult(new PasswordResult(PasswordStatus.Error, Message: "LDAP server nie je nastavený."));
        if (string.IsNullOrEmpty(password)) return Task.FromResult(new PasswordResult(PasswordStatus.Invalid));

        var (user, domain, isUpn) = UserNameParser.Parse(username, options.Value.DefaultDomain);
        string bindName = isUpn ? user : (!string.IsNullOrWhiteSpace(o.UpnSuffix) ? $"{user}@{o.UpnSuffix}" : $"{domain}\\{user}");
        string sam = isUpn ? user[..user.IndexOf('@')] : user;

        try
        {
            using var conn = new LdapConnection(new LdapDirectoryIdentifier(o.Server, o.Port));
            conn.SessionOptions.ProtocolVersion = 3;
            conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            if (o.UseSsl)
            {
                conn.SessionOptions.SecureSocketLayer = true;
                if (o.IgnoreCertificateErrors) conn.SessionOptions.VerifyServerCertificate = (_, _) => true;
            }
            conn.AuthType = AuthType.Basic;
            conn.Timeout = TimeSpan.FromSeconds(15);
            conn.Bind(new NetworkCredential(bindName, password));

            var filter = isUpn
                ? $"(&(objectCategory=person)(userPrincipalName={Escape(user)}))"
                : $"(&(objectCategory=person)(sAMAccountName={Escape(sam)}))";
            var search = (SearchResponse)conn.SendRequest(new SearchRequest(o.BaseDn, filter, SearchScope.Subtree, "distinguishedName", "displayName", "givenName", "sAMAccountName"));
            if (search.Entries.Count == 0) return Task.FromResult(new PasswordResult(PasswordStatus.Error, Message: "Účet sa v AD nenašiel."));
            var entry = search.Entries[0];
            string dn = entry.DistinguishedName;
            string display = Attr(entry, "displayName") ?? sam;
            string samName = Attr(entry, "sAMAccountName") ?? sam;

            // Všetky skupiny vrátane vnorených (LDAP_MATCHING_RULE_IN_CHAIN).
            var groupSearch = (SearchResponse)conn.SendRequest(new SearchRequest(o.BaseDn,
                $"(&(objectCategory=group)(member:1.2.840.113556.1.4.1941:={Escape(dn)}))", SearchScope.Subtree, "sAMAccountName", "cn"));
            var groups = groupSearch.Entries.Cast<SearchResultEntry>()
                .Select(e => Attr(e, "sAMAccountName") ?? Attr(e, "cn") ?? "")
                .Where(g => g.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            string? netbios = domain ?? options.Value.DefaultDomain;
            return Task.FromResult(new PasswordResult(PasswordStatus.Ok,
                new UserIdentity(netbios != null ? $"{netbios}\\{samName}" : samName, display, samName, netbios, groups,
                    UserNameParser.CleanGivenName(Attr(entry, "givenName")))));
        }
        catch (LdapException ex) when (ex.ErrorCode == 49)
        {
            var msg = ex.ServerErrorMessage ?? "";
            var status = msg.Contains("data 532") ? PasswordStatus.Expired
                : msg.Contains("data 773") ? PasswordStatus.MustChange
                : msg.Contains("data 775") ? PasswordStatus.Locked
                : msg.Contains("data 533") || msg.Contains("data 701") ? PasswordStatus.Disabled
                : PasswordStatus.Invalid;
            return Task.FromResult(new PasswordResult(status));
        }
        catch (Exception ex)
        {
            log.LogError(ex, "LDAP overenie zlyhalo");
            return Task.FromResult(new PasswordResult(PasswordStatus.Error, Message: "AD server nie je dostupný."));
        }
    }

    public Task<string?> ChangePasswordAsync(string username, string oldPassword, string newPassword, CancellationToken ct) =>
        Task.FromResult<string?>("V režime LDAP portál heslo nemení. Zmeňte ho na doménovom PC (Ctrl+Alt+Del) alebo kontaktujte správcu.");

    internal static string? Attr(SearchResultEntry e, string name) =>
        e.Attributes.Contains(name) && e.Attributes[name].Count > 0 ? e.Attributes[name][0]?.ToString() : null;

    internal static string Escape(string s)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\5c"); break;
                case '*': sb.Append(@"\2a"); break;
                case '(': sb.Append(@"\28"); break;
                case ')': sb.Append(@"\29"); break;
                case '\0': sb.Append(@"\00"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}

/// <summary>Testovacie účty z config.json – len na vývoj a ukážku bez AD. V produkcii nepoužívať.</summary>
public sealed class DemoPasswordVerifier(IOptions<PortalOptions> options) : IPasswordVerifier
{
    public string Name => "Demo";

    public Task<PasswordResult> VerifyAsync(string username, string password, CancellationToken ct)
    {
        var u = options.Value.DemoUsers.FirstOrDefault(x => string.Equals(x.Username, username.Trim(), StringComparison.OrdinalIgnoreCase));
        if (u == null || !CryptographicEquals(u.Password, password)) return Task.FromResult(new PasswordResult(PasswordStatus.Invalid));
        return Task.FromResult(new PasswordResult(PasswordStatus.Ok, new UserIdentity(u.Username, u.Username, u.Username, options.Value.InitialSystem.RdpDomain, u.Groups,
            UserNameParser.CleanGivenName(u.GivenName))));
    }

    public Task<string?> ChangePasswordAsync(string username, string oldPassword, string newPassword, CancellationToken ct) =>
        Task.FromResult<string?>("V demo režime sa heslo nemení.");

    private static bool CryptographicEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));
}
