using System.Text.Json;
using Rsx.Portal.Data;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Tests;

public class BrandingTests
{
    [Fact]
    public void OldSettings_KeepTheOriginalLook()
    {
        // Nastavenia uložené staršou verziou nemajú tému ani ďalšie voľby vzhľadu.
        var json = """{"branding":{"portalName":"Portál","accentColor":"#112233","assetVersion":5}}""";
        var s = JsonSerializer.Deserialize<PortalSettings>(json, PortalDb.Json)!;
        Assert.Equal(PortalTheme.Default, s.Branding.Theme);
        Assert.Equal(10, s.Branding.CornerRadius);
        Assert.Equal(Density.Normal, s.Branding.Density);
        Assert.Equal(LoginBackground.Gradient, s.Branding.LoginBackground);
        Assert.False(s.Branding.AllowUserTheme);
        Assert.Null(s.Branding.LogoLetter);
    }

    [Fact]
    public void Theme_IsSerializedAsText()
    {
        var s = JsonSerializer.Serialize(new BrandingSettings { Theme = PortalTheme.Sidebar, Density = Density.Compact }, PortalDb.Json);
        Assert.Contains("\"theme\":\"Sidebar\"", s);
        Assert.Contains("\"density\":\"Compact\"", s);
    }
}
