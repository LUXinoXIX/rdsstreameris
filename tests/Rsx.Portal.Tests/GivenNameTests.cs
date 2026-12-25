using Microsoft.Extensions.Options;
using Rsx.Portal.Auth;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Tests;

public class GivenNameTests
{
    [Theory]
    [InlineData("Jana", "Jana")]
    [InlineData("  Jana Mária ", "Jana Mária")]
    [InlineData("   ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task Greeting_name_is_trimmed_or_missing_never_the_login(string? configured, string? expected)
    {
        var o = new PortalOptions();
        o.DemoUsers.Add(new DemoUser { Username = "jana.vzorova", Password = "x", GivenName = configured });
        var r = await new DemoPasswordVerifier(Options.Create(o)).VerifyAsync("jana.vzorova", "x", default);
        Assert.Equal(PasswordStatus.Ok, r.Status);
        Assert.Equal(expected, r.User!.GivenName);
    }
}
