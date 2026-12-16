namespace Rsx.Portal.Apps;

/// <summary>Kto sa pýta: meno, SID a skupiny (názvy aj SID) zistené pri prihlásení alebo z AD.</summary>
public sealed record AccessSubject(
    string Username,                 // DOMENA\meno alebo meno
    string? SamAccountName,
    string? UserSid,
    IReadOnlyCollection<string> GroupNames,
    IReadOnlyCollection<string> GroupSids,
    bool IsAdmin);

public static class AppAccess
{
    /// <summary>Priradenie, cez ktoré používateľ aplikáciu vidí, alebo null.</summary>
    public static AppAssignment? FindMatch(AppDefinition app, AccessSubject s)
    {
        // Najprv priame priradenie používateľovi, potom skupiny.
        foreach (var a in app.Assignments.OrderBy(a => a.Kind == AssignmentKind.User ? 0 : 1))
            if (Matches(a, s)) return a;
        return null;
    }

    public static bool CanUse(AppDefinition app, AccessSubject s) =>
        app.Enabled && (s.IsAdmin || FindMatch(app, s) != null);

    public static bool Matches(AppAssignment a, AccessSubject s)
    {
        if (a.Kind == AssignmentKind.User)
        {
            if (!string.IsNullOrEmpty(a.Sid) && !string.IsNullOrEmpty(s.UserSid))
                return string.Equals(a.Sid, s.UserSid, StringComparison.OrdinalIgnoreCase);
            return NameEquals(a.Name, s.SamAccountName) || NameEquals(a.Name, s.Username) || NameEquals(a.Name, ShortName(s.Username));
        }

        if (!string.IsNullOrEmpty(a.Sid) && s.GroupSids.Count > 0)
            return s.GroupSids.Contains(a.Sid, StringComparer.OrdinalIgnoreCase);
        return s.GroupNames.Contains(a.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static bool NameEquals(string a, string? b) =>
        !string.IsNullOrEmpty(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string ShortName(string u)
    {
        var bs = u.LastIndexOf('\\');
        return bs >= 0 ? u[(bs + 1)..] : u;
    }
}
