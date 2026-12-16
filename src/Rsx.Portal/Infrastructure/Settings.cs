using System.Text.Json.Serialization;

namespace Rsx.Portal.Infrastructure;

/// <summary>Nastavenia, ktoré mení admin v portáli (uložené v databáze).</summary>
public sealed class PortalSettings
{
    public BrandingSettings Branding { get; set; } = new();
    public MfaSettings Mfa { get; set; } = new();
    public SystemSettings System { get; set; } = new();
}

public sealed class BrandingSettings
{
    public string PortalName { get; set; } = "RSX Portál";
    public string AccentColor { get; set; } = "#2563eb";
    public string? LoginMessage { get; set; }
    /// <summary>Zmení sa pri nahratí loga, aby prehliadač nepoužil starú verziu z cache.</summary>
    public long AssetVersion { get; set; }

    /// <summary>Téma portálu. Default = pôvodný vzhľad (svetlý/tmavý podľa systému), kým admin nevyberie inú.</summary>
    public PortalTheme Theme { get; set; } = PortalTheme.Default;
    /// <summary>Zaoblenie rohov v px (0–24). 10 = pôvodný vzhľad.</summary>
    public int CornerRadius { get; set; } = 10;
    public Density Density { get; set; } = Density.Normal;
    /// <summary>Písmeno (max. 2 znaky) v štvorčeku s farbou akcentu, keď nie je nahrané logo. Prázdne = len názov.</summary>
    public string? LogoLetter { get; set; }
    public LoginBackground LoginBackground { get; set; } = LoginBackground.Gradient;
    /// <summary>Stmavenie obrázka na pozadí prihlásenia v percentách (0–70).</summary>
    public int LoginImageDim { get; set; } = 30;
    /// <summary>Používateľ si môže v hlavičke zvoliť inú tému (uloží sa v jeho prehliadači).</summary>
    public bool AllowUserTheme { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PortalTheme { Default, Light, Dark, Sidebar }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Density { Compact, Normal, Spacious }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum LoginBackground { Gradient, Solid, Image }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MfaMode { None, Totp, Radius }

public sealed class MfaSettings
{
    public MfaMode Mode { get; set; } = MfaMode.None;
    /// <summary>Z vnútornej siete (InternalNetworks) sa MFA nepýta.</summary>
    public bool SkipForInternalNetworks { get; set; }
    public List<string> InternalNetworks { get; set; } = new() { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" };
    public int RememberDeviceDays { get; set; }
    public int MaxFailedCodes { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 15;
    /// <summary>Automatické odhlásenie po nečinnosti (bez myši a klávesnice) v minútach, 0 = vypnuté.</summary>
    public int IdleLogoutMinutes { get; set; }
    /// <summary>Najdlhšie trvanie prihlásenia v hodinách (potom treba znova prihlásiť), 0 = vypnuté.</summary>
    public int MaxSessionHours { get; set; }
    public TotpSettings Totp { get; set; } = new();
    public RadiusSettings Radius { get; set; } = new();
}

public sealed class TotpSettings
{
    public string Issuer { get; set; } = "RSX Portál";
    /// <summary>Tolerancia v krokoch po 30 s (1 = ±30 s).</summary>
    public int AllowedDriftSteps { get; set; } = 1;
    /// <summary>Používateľ bez registrovaného autentifikátora sa musí zaregistrovať pri prihlásení.</summary>
    public bool RequireEnrollment { get; set; } = true;
}

public sealed class RadiusSettings
{
    public string Server { get; set; } = "";
    public int Port { get; set; } = 1812;
    public string? BackupServer { get; set; }
    /// <summary>Zdieľané tajomstvo – v DB šifrované (Data Protection / DPAPI). V API sa nikdy nevracia.</summary>
    public string? SecretProtected { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
    /// <summary>RADIUS používa push notifikáciu – políčko kód sa nahradí hláškou a odošle sa AD heslo.</summary>
    public bool PushMode { get; set; }
    public string NasIdentifier { get; set; } = "rsx-portal";
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PrintMode { Agent, Pdf, Disabled }

public sealed class SystemSettings
{
    /// <summary>RDP hostiteľ (RD Session Host). Portál beží priamo na ňom, preto predvolene localhost/FQDN.</summary>
    public string RdpHost { get; set; } = "";
    public int RdpPort { get; set; } = 3389;
    /// <summary>nla, tls, rdp alebo any.</summary>
    public string RdpSecurity { get; set; } = "nla";
    public bool RdpIgnoreCertificate { get; set; } = true;
    /// <summary>Doména pre RDP prihlásenie (ak meno neobsahuje doménu).</summary>
    public string? RdpDomain { get; set; }
    /// <summary>RD Gateway pre natívne .rdp (aplikácie s čítačkou kariet).</summary>
    public string? GatewayHost { get; set; }
    /// <summary>Verejné meno RDP servera pre natívny klient (ak sa líši od RdpHost).</summary>
    public string? NativeRdpHost { get; set; }
    public string? KeyboardLayout { get; set; }
    public string DriveName { get; set; } = "Môj počítač – prenos";
    public int PrintAgentPort { get; set; } = 47631;
    /// <summary>Prototyp: presmerovať čítačku kariet z klientskeho PC cez lokálneho agenta (aj v prehliadači).</summary>
    public bool SmartCardAgent { get; set; }
    public string? Timezone { get; set; } = "Europe/Bratislava";
}
