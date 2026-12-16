namespace Rsx.Portal.Apps;

/// <summary>Kto sa pýta: meno, voliteľne SID a skupiny (názvy, voliteľne SID) zistené pri prihlásení.</summary>
public sealed record AccessSubject(
    string Username,                 // DOMENA\meno alebo meno
    string? SamAccountName,
    string? UserSid,
    IReadOnlyCollection<string> GroupNames,
    IReadOnlyCollection<string> GroupSids,
    bool IsAdmin);

/// <summary>Rozhoduje, ktoré aplikácie používateľ vidí a smie spustiť.</summary>
public static class AppAccess
{
    /// <summary>Priradenie, cez ktoré používateľ aplikáciu vidí (najprv priame priradenie, potom skupiny), alebo null.</summary>
    public static AppAssignment? FindMatch(AppDefinition app, AccessSubject s)
    {
        foreach (var a in app.Assignments.Where(a => a.Kind == AssignmentKind.User).Concat(app.Assignments.Where(a => a.Kind == AssignmentKind.Group)))
            if (Matches(a, s)) return a;
        return null;
    }

    public static bool CanUse(AppDefinition app, AccessSubject s) =>
        app.Enabled && (s.IsAdmin || FindMatch(app, s) != null);

    public static bool Matches(AppAssignment a, AccessSubject s)
    {
        if (a.Kind == AssignmentKind.User)
        {
            // SID rozhoduje len vtedy, keď ho poznáme na oboch stranách; inak sa porovná meno.
            if (!string.IsNullOrEmpty(a.Sid) && !string.IsNullOrEmpty(s.UserSid))
                return string.Equals(a.Sid, s.UserSid, StringComparison.OrdinalIgnoreCase);
            return NameEquals(a.Name, s.SamAccountName) || NameEquals(a.Name, ShortName(s.Username));
        }

        // SID skupín poznáme len pri prihlásení cez AD; bez nich (demo, LDAP bez tokenGroups) sa porovná názov.
        if (!string.IsNullOrEmpty(a.Sid) && s.GroupSids.Count > 0)
            return s.GroupSids.Contains(a.Sid, StringComparer.OrdinalIgnoreCase);
        return s.GroupNames.Any(g => NameEquals(a.Name, g));
    }

    /// <summary>
    /// Zjednotí priradenia: orezané mená bez domény, bez prázdnych a duplicít, SID len platný.
    /// Starý záznam bez priradení prevedie zo zoznamu skupín (len pri načítaní z databázy, convertLegacy = true;
    /// zo vstupu admina nie, inak by sa po odobratí všetkých priradení vrátili staré skupiny) a zoznam skupín
    /// (starý formát) odvodí z priradení.
    /// </summary>
    public static void Normalize(AppDefinition app, bool convertLegacy = true)
    {
        var source = app.Assignments ?? new List<AppAssignment>();
        if (convertLegacy && source.Count == 0 && app.AllowedGroups is { Count: > 0 })
            source = app.AllowedGroups.Select(g => new AppAssignment { Kind = AssignmentKind.Group, Name = g }).ToList();

        var list = new List<AppAssignment>();
        foreach (var a in source)
        {
            if (a == null) continue;
            var name = ShortName((a.Name ?? "").Trim()).Trim();
            if (name.Length == 0 || name.Length > 256) continue;
            var sid = a.Sid?.Trim();
            var n = new AppAssignment
            {
                Kind = a.Kind == AssignmentKind.User ? AssignmentKind.User : AssignmentKind.Group,
                Name = name,
                Sid = IsSid(sid) ? sid!.ToUpperInvariant() : null,
                DisplayName = string.IsNullOrWhiteSpace(a.DisplayName) ? null : a.DisplayName.Trim(),
            };
            if (list.Any(x => Key(x) == Key(n))) continue;
            list.Add(n);
        }
        app.Assignments = list;
        app.AllowedGroups = list.Where(a => a.Kind == AssignmentKind.Group).Select(a => a.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Key(AppAssignment a) => $"{a.Kind}|{(a.Sid ?? a.Name).ToUpperInvariant()}";

    public static bool SameAssignments(AppDefinition a, AppDefinition b) =>
        a.Assignments.Select(Key).Order().SequenceEqual(b.Assignments.Select(Key).Order());

    public static string Describe(AppAssignment a) => (a.Kind == AssignmentKind.User ? "používateľ " : "skupina ") + a.Name;

    public static bool IsSid(string? sid)
    {
        if (string.IsNullOrEmpty(sid) || sid.Length > 200 || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = sid.Split('-');
        return parts.Length >= 3 && parts.Skip(2).All(p => p.Length > 0 && p.Length <= 15 && p.All(char.IsAsciiDigit));
    }

    private static bool NameEquals(string a, string? b) =>
        !string.IsNullOrEmpty(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ShortName(string u)
    {
        var bs = u.LastIndexOf('\\');
        return bs >= 0 ? u[(bs + 1)..] : u;
    }
}
