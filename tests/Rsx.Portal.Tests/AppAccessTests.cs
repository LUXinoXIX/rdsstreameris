using System.Text.Json;
using Rsx.Portal.Apps;
using Rsx.Portal.Data;

namespace Rsx.Portal.Tests;

public class AppAccessTests
{
    private static AccessSubject Subject(string user, string[] groups, string? userSid = null, string[]? groupSids = null, bool admin = false) =>
        new(user, null, userSid, groups, groupSids ?? Array.Empty<string>(), admin);

    private static AppDefinition App(params AppAssignment[] a) => new() { Id = "x", Name = "X", Assignments = a.ToList() };
    private static AppAssignment G(string name, string? sid = null) => new() { Kind = AssignmentKind.Group, Name = name, Sid = sid };
    private static AppAssignment U(string name, string? sid = null) => new() { Kind = AssignmentKind.User, Name = name, Sid = sid };

    [Fact]
    public void GroupByName_IgnoresCase()
    {
        var app = App(G("APP-Uctovnictvo"));
        Assert.True(AppAccess.CanUse(app, Subject(@"FIRMA\jan.vzor", new[] { "app-uctovnictvo" })));
        Assert.False(AppAccess.CanUse(app, Subject(@"FIRMA\jan.vzor", new[] { "Ina-Skupina" })));
    }

    [Fact]
    public void NoAssignments_OnlyAdmins()
    {
        var app = App();
        Assert.False(AppAccess.CanUse(app, Subject("jan.vzor", new[] { "Domain Users" })));
        Assert.True(AppAccess.CanUse(app, Subject("admin", Array.Empty<string>(), admin: true)));
    }

    [Fact]
    public void DisabledApp_NobodyIncludingAdmins()
    {
        var app = App(G("Vsetci"));
        app.Enabled = false;
        Assert.False(AppAccess.CanUse(app, Subject("jan.vzor", new[] { "Vsetci" }, admin: true)));
    }

    [Fact]
    public void UserByName_MatchesWithOrWithoutDomain()
    {
        var app = App(U("jan.vzor"));
        Assert.True(AppAccess.CanUse(app, Subject(@"FIRMA\Jan.Vzor", Array.Empty<string>())));
        Assert.True(AppAccess.CanUse(app, Subject("jan.vzor", Array.Empty<string>())));
        Assert.False(AppAccess.CanUse(app, Subject(@"FIRMA\eva.vzorova", Array.Empty<string>())));
    }

    [Fact]
    public void UserAssignment_IsReportedBeforeGroup()
    {
        var app = App(G("Vsetci"), U("jan.vzor"));
        var m = AppAccess.FindMatch(app, Subject("jan.vzor", new[] { "Vsetci" }));
        Assert.Equal(AssignmentKind.User, m!.Kind);
    }

    [Fact]
    public void Sid_WinsOverNameWhenKnown()
    {
        // Skupina premenovaná v AD: SID sedí, názov nie.
        var app = App(G("Stary-Nazov", "S-1-5-21-1-2-3-1105"));
        Assert.True(AppAccess.CanUse(app, Subject("jan", new[] { "Novy-Nazov" }, groupSids: new[] { "S-1-5-21-1-2-3-1105" })));
        // Iná skupina s rovnakým starým názvom, ale iným SID, prístup nedá.
        Assert.False(AppAccess.CanUse(app, Subject("jan", new[] { "Stary-Nazov" }, groupSids: new[] { "S-1-5-21-1-2-3-9999" })));
        // Bez SID skupín (napr. demo) rozhodne názov.
        Assert.True(AppAccess.CanUse(app, Subject("jan", new[] { "stary-nazov" })));
    }

    [Fact]
    public void UserSid_WinsOverNameWhenKnown()
    {
        var app = App(U("jan.vzor", "S-1-5-21-1-2-3-2001"));
        Assert.True(AppAccess.CanUse(app, Subject("jan.novak", Array.Empty<string>(), userSid: "S-1-5-21-1-2-3-2001")));
        Assert.False(AppAccess.CanUse(app, Subject("jan.vzor", Array.Empty<string>(), userSid: "S-1-5-21-1-2-3-2002")));
    }

    [Fact]
    public void Normalize_ConvertsLegacyGroupsAndCleansUp()
    {
        var json = """{"id":"a","name":"A","allowedGroups":["APP-A"," app-a ","","APP-B"]}""";
        var app = JsonSerializer.Deserialize<AppDefinition>(json, PortalDb.Json)!;
        AppAccess.Normalize(app);
        Assert.Equal(new[] { "APP-A", "APP-B" }, app.Assignments.Select(a => a.Name));
        Assert.All(app.Assignments, a => Assert.Equal(AssignmentKind.Group, a.Kind));
        Assert.Equal(new[] { "APP-A", "APP-B" }, app.AllowedGroups);
    }

    [Fact]
    public void Normalize_StripsDomainDropsBadSidAndDuplicates()
    {
        var app = App(G(@"FIRMA\APP-A"), G("app-a"), U("jan", "nie-je-sid"), U("eva", "s-1-5-21-1-2-3-500"), G("  "));
        AppAccess.Normalize(app);
        Assert.Equal(3, app.Assignments.Count);
        Assert.Equal("APP-A", app.Assignments[0].Name);
        Assert.Null(app.Assignments[1].Sid);
        Assert.Equal("S-1-5-21-1-2-3-500", app.Assignments[2].Sid);
        // Starý formát nesie len skupiny, aby ich videla aj staršia verzia portálu.
        Assert.Equal(new[] { "APP-A" }, app.AllowedGroups);
    }

    [Fact]
    public void Normalize_NewFormatWinsOverLegacyList()
    {
        var json = """{"id":"a","name":"A","assignments":[{"kind":"User","name":"jan"}],"allowedGroups":[]}""";
        var app = JsonSerializer.Deserialize<AppDefinition>(json, PortalDb.Json)!;
        AppAccess.Normalize(app);
        Assert.Single(app.Assignments);
        Assert.Equal(AssignmentKind.User, app.Assignments[0].Kind);
        Assert.Empty(app.AllowedGroups);
    }

    [Fact]
    public void Normalize_AdminInput_RemovingAllAssignmentsDoesNotRestoreOldGroups()
    {
        // Admin odobral všetky priradenia, editor však ešte poslal starý zoznam skupín.
        var app = new AppDefinition { Id = "a", Name = "A", Assignments = new(), AllowedGroups = new() { "APP-A", "APP-B" } };
        AppAccess.Normalize(app, convertLegacy: false);
        Assert.Empty(app.Assignments);
        Assert.Empty(app.AllowedGroups);
        Assert.False(AppAccess.CanUse(app, Subject("jan", new[] { "APP-A" })));
    }

    [Fact]
    public void Kind_IsSerializedAsText()
    {
        var s = JsonSerializer.Serialize(U("jan"), PortalDb.Json);
        Assert.Contains("\"kind\":\"User\"", s);
    }

    [Theory]
    [InlineData("S-1-5-21-123-456-789-1001", true)]
    [InlineData("S-1-5-32-544", true)]
    [InlineData("S-1-", false)]
    [InlineData("S-1-5-x", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsSid(string? sid, bool ok) => Assert.Equal(ok, AppAccess.IsSid(sid));
}

public class SidTests
{
    [Theory]
    [InlineData("S-1-5-21-3623811015-3361044348-30300820-1013")]
    [InlineData("S-1-5-32-544")]
    [InlineData("S-1-1-0")]
    public void RoundTrip(string sid) => Assert.Equal(sid, Rsx.Portal.Auth.Sid.ToText(Rsx.Portal.Auth.Sid.ToBytes(sid)));

    [Fact]
    public void KnownBinary()
    {
        // S-1-5-32-544 (Administrators)
        var b = new byte[] { 1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0, 0x20, 0x02, 0, 0 };
        Assert.Equal("S-1-5-32-544", Rsx.Portal.Auth.Sid.ToText(b));
        Assert.Equal(@"\01\02\00\00\00\00\00\05\20\00\00\00\20\02\00\00", Rsx.Portal.Auth.Sid.ToLdapFilter("S-1-5-32-544"));
    }

    [Fact]
    public void Truncated_Throws() => Assert.Throws<ArgumentException>(() => Rsx.Portal.Auth.Sid.ToText(new byte[] { 1, 2, 0, 0, 0, 0, 0, 5, 32, 0 }));
}
