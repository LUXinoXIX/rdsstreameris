namespace Rsx.Portal.Infrastructure;

/// <summary>Statická konfigurácia zo súboru config.json (zapisuje ju inštalátor).</summary>
public sealed class PortalOptions
{
    public const string Section = "Portal";

    /// <summary>Priečinok s databázou, kľúčmi a logmi. Predvolene %ProgramData%\RsxPortal.</summary>
    public string? DataDir { get; set; }

    /// <summary>Windows (LogonUser + skupiny z tokenu), Ldap, alebo Demo (len na vývoj/test).</summary>
    public string AuthProvider { get; set; } = "Windows";

    /// <summary>AD/lokálne skupiny, ktorých členovia majú prístup do adminu.</summary>
    public List<string> AdminGroups { get; set; } = new();

    /// <summary>Predvolená doména, ak používateľ zadá meno bez domény.</summary>
    public string? DefaultDomain { get; set; }

    public LdapOptions Ldap { get; set; } = new();

    public List<DemoUser> DemoUsers { get; set; } = new();

    /// <summary>Počiatočné systémové nastavenia (po prvom štarte sa spravujú v admine).</summary>
    public SystemSettings InitialSystem { get; set; } = new();

    /// <summary>HTTPS certifikát: odtlačok v LocalMachine\My, alebo PFX súbor.</summary>
    public string? CertificateThumbprint { get; set; }
    public string? CertificatePfx { get; set; }
    public string? CertificatePfxPassword { get; set; }

    /// <summary>Názov plánovanej úlohy, ktorá spúšťa guacd vo WSL2 (watchdog ju vie naštartovať).</summary>
    public string? GuacdWatchdogTask { get; set; } = "RSX guacd";

    /// <summary>Povoliť zápis RemoteApp do TSAppAllowList (len Windows).</summary>
    public bool PublishRemoteApps { get; set; } = true;

    /// <summary>Prefix aliasov, ktoré portál smie spravovať v TSAppAllowList. Iné položky nikdy nemení.</summary>
    public string AliasPrefix { get; set; } = "RSX_";

    /// <summary>Odtlačok certifikátu na podpis .rdp súborov (rdpsign.exe). Nepovinné.</summary>
    public string? RdpSigningThumbprint { get; set; }
}

public sealed class LdapOptions
{
    public string Server { get; set; } = "";
    public int Port { get; set; } = 636;
    public bool UseSsl { get; set; } = true;
    public string BaseDn { get; set; } = "";
    /// <summary>UPN prípona, napr. example.local – meno "jano" sa overí ako jano@example.local.</summary>
    public string UpnSuffix { get; set; } = "";
    public bool IgnoreCertificateErrors { get; set; }
}

public sealed class DemoUser
{
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public List<string> Groups { get; set; } = new();
}
