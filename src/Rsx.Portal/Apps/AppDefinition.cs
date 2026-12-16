using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Rsx.Portal.Apps;

public sealed class AppDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Category { get; set; }
    /// <summary>Alias v TSAppAllowList, vždy s prefixom (napr. RSX_Word).</summary>
    public string Alias { get; set; } = "";
    /// <summary>Cesta k .exe na RD Session Hoste.</summary>
    public string ExePath { get; set; } = "";
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    /// <summary>Ikona ako data URL (PNG/SVG), max. ~256 kB.</summary>
    public string? Icon { get; set; }
    /// <summary>Používatelia a AD skupiny, ktorí aplikáciu vidia. Prázdne = nikto (okrem adminov).</summary>
    public List<AppAssignment> Assignments { get; set; } = new();
    /// <summary>
    /// Názvy priradených skupín v starom formáte. Portál ho stále zapisuje (odvodené z <see cref="Assignments"/>),
    /// aby návrat na staršiu verziu nezrušil prístupy skupín; starý záznam bez priradení sa z neho prevedie.
    /// </summary>
    public List<string> AllowedGroups { get; set; } = new();
    public Infrastructure.PrintMode Printing { get; set; } = Infrastructure.PrintMode.Agent;
    public bool ClipboardCopy { get; set; } = true;
    public bool ClipboardPaste { get; set; } = true;
    public bool Drive { get; set; } = true;
    public bool Upload { get; set; } = true;
    public bool Download { get; set; } = true;
    public bool Audio { get; set; } = true;
    /// <summary>Vyžaduje čítačku kariet: otvára sa cez .rdp v natívnom RDP klientovi.</summary>
    public bool RequiresSmartCard { get; set; }
    /// <summary>Hlavné okno aplikácie sa po spustení roztiahne na celú kartu (len okná, ktoré sa dajú maximalizovať).</summary>
    public bool StartMaximized { get; set; }
    public bool Enabled { get; set; } = true;
    public int SortOrder { get; set; }
}

public enum AssignmentKind { Group, User }

/// <summary>
/// Priradenie aplikácie používateľovi alebo AD skupine. Ak je známy SID, porovnáva sa SID (prežije premenovanie v AD),
/// inak sa porovnáva názov (starý záznam, demo režim, ručne zadaná skupina).
/// </summary>
public sealed class AppAssignment
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AssignmentKind Kind { get; set; } = AssignmentKind.Group;
    /// <summary>sAMAccountName skupiny alebo používateľa, bez domény.</summary>
    public string Name { get; set; } = "";
    public string? Sid { get; set; }
    /// <summary>Zobrazované meno z AD (len informačne).</summary>
    public string? DisplayName { get; set; }
}

public static partial class AliasRules
{
    [GeneratedRegex("^[A-Za-z0-9_]{1,60}$")]
    private static partial Regex AliasRegex();

    public static string Normalize(string alias, string prefix)
    {
        alias = alias.Trim();
        if (!alias.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) alias = prefix + alias;
        return alias;
    }

    public static bool IsValid(string alias, string prefix) =>
        AliasRegex().IsMatch(alias) && alias.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && alias.Length > prefix.Length;
}
