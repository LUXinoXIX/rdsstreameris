using System.Text.Json;
using Microsoft.Extensions.Options;
using Rsx.Portal.Api;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Tests;

public class AppAccessTests
{
    private const string GroupSid = "S-1-5-21-1111111111-2222222222-3333333333-1105";
    private const string UserSid = "S-1-5-21-1111111111-2222222222-3333333333-1201";

    private static AccessSubject Subject(string[]? groups = null, string[]? groupSids = null, string? userSid = UserSid, bool admin = false) =>
        new("EXAMPLE\\jan.vzor", "jan.vzor", userSid, groups ?? new[] { "APP-Uctovnictvo" }, groupSids ?? new[] { GroupSid }, admin);

    private static AppDefinition App(params AppAssignment[] a) => new() { Id = "x", Name = "X", Assignments = a.ToList() };

    [Fact]
    public void Group_matches_by_sid_even_when_renamed()
    {
        var app = App(new AppAssignment { Kind = AssignmentKind.Group, Name = "StaryNazov", Sid = GroupSid });
        Assert.True(AppAccess.CanUse(app, Subject()));
    }

    [Fact]
    public void Group_with_sid_does_not_match_same_name_with_other_sid()
    {
        var app = App(new AppAssignment { Kind = AssignmentKind.Group, Name = "APP-Uctovnictvo", Sid = "S-1-5-21-9-9-9-1000" });
        Assert.False(AppAccess.CanUse(app, Subject()));
    }

    [Fact]
    public void Group_without_sid_matches_by_name()
    {
        var app = App(new AppAssignment { Kind = AssignmentKind.Group, Name = "app-uctovnictvo" });
        Assert.True(AppAccess.CanUse(app, Subject()));
    }

    [Fact]
    public void Subject_without_sids_falls_back_to_names()
    {
        var app = App(new AppAssignment { Kind = AssignmentKind.Group, Name = "APP-Uctovnictvo", Sid = GroupSid });
        Assert.True(AppAccess.CanUse(app, Subject(groupSids: Array.Empty<string>(), userSid: null)));
    }

    [Fact]
    public void User_assignment_by_sid_and_by_name()
    {
        var bySid = App(new AppAssignment { Kind = AssignmentKind.User, Name = "iny.nazov", Sid = UserSid });
        var byName = App(new AppAssignment { Kind = AssignmentKind.User, Name = "JAN.VZOR" });
        var other = App(new AppAssignment { Kind = AssignmentKind.User, Name = "eva.vzorova" });
        var s = Subject(groups: Array.Empty<string>(), groupSids: Array.Empty<string>());
        Assert.True(AppAccess.CanUse(bySid, s));
        Assert.True(AppAccess.CanUse(byName, s));
        Assert.False(AppAccess.CanUse(other, s));
        var m = AppAccess.FindMatch(bySid, s);
        Assert.Equal(AssignmentKind.User, m!.Kind);
    }

    [Fact]
    public void Empty_assignments_only_admins_and_disabled_hidden()
    {
        var app = App();
        Assert.False(AppAccess.CanUse(app, Subject()));
        Assert.True(AppAccess.CanUse(app, Subject(admin: true)));
        app.Enabled = false;
        Assert.False(AppAccess.CanUse(app, Subject(admin: true)));
    }

    [Fact]
    public void Legacy_allowed_groups_are_upgraded()
    {
        var a = JsonSerializer.Deserialize<AppDefinition>("""{"id":"x","name":"X","allowedGroups":["APP-A"," ","APP-B"]}""", PortalDb.Json)!;
        PortalDb.UpgradeLegacy(a);
        Assert.Null(a.AllowedGroups);
        Assert.Equal(new[] { "APP-A", "APP-B" }, a.Assignments.Select(x => x.Name));
        Assert.All(a.Assignments, x => Assert.Equal(AssignmentKind.Group, x.Kind));
        var json = JsonSerializer.Serialize(a, PortalDb.Json);
        Assert.DoesNotContain("allowedGroups", json);
        Assert.Contains("\"kind\":\"Group\"", json);
    }

    [Theory]
    [InlineData("S-1-5-21-1111111111-2222222222-3333333333-1105")]
    [InlineData("S-1-5-32-544")]
    [InlineData("S-1-1-0")]
    public void Sid_roundtrip(string sid)
    {
        Assert.Equal(sid, SidUtil.ToSidString(SidUtil.ToBytes(sid)));
    }

    [Fact]
    public void Sid_ldap_filter_value()
    {
        Assert.Equal(@"\01\02\00\00\00\00\00\05\20\00\00\00\20\02\00\00", SidUtil.ToLdapFilterValue("S-1-5-32-544"));
        Assert.False(SidUtil.IsValid("S-1-5-x"));
        Assert.False(SidUtil.IsValid(null));
    }

    [Fact]
    public async Task Normalize_resolves_missing_sids_and_dedupes()
    {
        var opts = Options.Create(new PortalOptions
        {
            AuthProvider = "Demo",
            AdminGroups = { "RSX-Admins" },
            DemoUsers = { new DemoUser { Username = "jan.vzor", Groups = { "APP-Uctovnictvo" } } },
        });
        var app = App(
            new AppAssignment { Kind = AssignmentKind.Group, Name = " EXAMPLE\\APP-Uctovnictvo " },
            new AppAssignment { Kind = AssignmentKind.Group, Name = "app-uctovnictvo" },
            new AppAssignment { Kind = AssignmentKind.Group, Name = "Neexistuje" },
            new AppAssignment { Kind = AssignmentKind.User, Name = "jan.vzor", Sid = "nie-je-sid" },
            new AppAssignment { Kind = AssignmentKind.User, Name = "  " });
        var unresolved = await AdminApi.NormalizeAssignmentsAsync(app, new DemoDirectory(opts), new DirectoryCredential("admin", null, "x"), CancellationToken.None);
        Assert.Equal(new[] { "APP-Uctovnictvo", "Neexistuje", "jan.vzor" }, app.Assignments.Select(a => a.Name));
        Assert.Null(app.Assignments[2].Sid);
        Assert.Equal(new[] { "Neexistuje" }, unresolved);
    }
}
