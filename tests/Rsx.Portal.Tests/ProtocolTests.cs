using System.Text;
using Rsx.Portal.Apps;
using Rsx.Portal.Auth;
using Rsx.Portal.Guac;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Tests;

public class GuacProtocolTests
{
    [Fact]
    public void Serializes_with_codepoint_lengths()
    {
        Assert.Equal("4.size,4.1024,3.768;", new GuacInstruction("size", "1024", "768").ToString());
        Assert.Equal("0.,4.ping;", new GuacInstruction("", "ping").ToString());
        // "š" je 1 kódový bod, emoji (surrogate pair) tiež 1
        Assert.Equal("4.name,5.Jano😀;", new GuacInstruction("name", "Jano😀").ToString());
        Assert.Equal("3.key,1.š;", new GuacInstruction("key", "š").ToString());
    }

    [Fact]
    public void Parses_split_stream_and_roundtrips()
    {
        var p = new GuacParser();
        p.Append("4.size,4.10");
        Assert.Empty(p.Drain());
        p.Append("24,3.768;5.mouse,1.1,1.2;4.name,5.Jano😀;3.ke");
        var items = p.Drain().ToList();
        Assert.Equal(3, items.Count);
        Assert.Equal("size", items[0].Instruction.Opcode);
        Assert.Equal(new[] { "1024", "768" }, items[0].Instruction.Args);
        Assert.Equal("Jano😀", items[2].Instruction.Args[0]);
        Assert.Equal("4.name,5.Jano😀;", items[2].Raw);
        p.Append("y,1.1;");
        Assert.Equal("3.key,1.1;", p.DrainRaw());
    }

    [Fact]
    public void Rejects_garbage()
    {
        var p = new GuacParser();
        p.Append("abc;");
        Assert.Throws<InvalidDataException>(() => p.Drain().ToList());
    }

    [Fact]
    public void Builds_native_rdp_options_for_remoteapp()
    {
        var app = new AppDefinition { Id = "word", Name = "Word", Alias = "RSX_Word", ExePath = "c:\\w.exe", Drive = true };
        var sys = new SystemSettings { RdpHost = "srv01.example.local", RdpDomain = "EXAMPLE" };
        var user = new UserIdentity("EXAMPLE\\jan.novak", "Ján Novák", "jan.novak", "EXAMPLE", new[] { "APP-Word" });
        var o = Rsx.Portal.Rdp.NativeTunnelHandler.BuildOptions(app, sys, user, "heslo", new ConnectionRequest(801, 600, 96, Array.Empty<string>(), new[] { "image/png" }, null), "C:\\data\\drives\\jan.novak");
        Assert.Equal("||RSX_Word", o.RemoteApp);
        Assert.Equal("srv01.example.local", o.Host);
        Assert.Equal(800, o.Width); // RDP vyžaduje párnu šírku
        Assert.Equal("RSX-Portal", o.ClientName);
        Assert.Equal("Môj počítač – prenos", o.DriveName);
    }

    [Fact]
    public void Key_mapper_uses_unicode_for_text_and_scancodes_for_shortcuts()
    {
        var k = new Rsx.Portal.Rdp.KeyMapper();
        Assert.Equal(new Rsx.Portal.Rdp.KeyMapper.KeyAction(true, 'š', false), k.Map(0x01000161, true)); // š
        Assert.Equal(new Rsx.Portal.Rdp.KeyMapper.KeyAction(true, 0x20AC, false), k.Map(0x010020AC, true)); // €
        Assert.Equal(new Rsx.Portal.Rdp.KeyMapper.KeyAction(false, 0x1C, false), k.Map(0xff0d, true));    // Enter
        k.Map(0xffe3, true); // Ctrl dole
        Assert.Equal(new Rsx.Portal.Rdp.KeyMapper.KeyAction(false, 0x2E, false), k.Map('c', true));       // Ctrl+C
        k.Map(0xffe9, true); // + Alt = AltGr
        Assert.Equal(new Rsx.Portal.Rdp.KeyMapper.KeyAction(true, '@', false), k.Map('@', true));
    }

    [Fact]
    public void Png_encoder_produces_valid_signature_and_size()
    {
        var bgra = new byte[4 * 3 * 2];
        var png = Rsx.Portal.Rdp.PngEncoder.Encode(bgra, 3, 2, 12, alpha: false);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        Assert.Equal(3, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
    }
}

public class AuthTests
{
    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1234567890L, "89005924")]
    public void Totp_matches_rfc6238_vectors(long time, string expected)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, Totp.Compute(secret, time / 30, 8));
    }

    [Fact]
    public void Totp_verifies_with_drift()
    {
        var secret = Totp.NewSecret();
        var now = DateTimeOffset.UtcNow;
        var code = Totp.Compute(secret, now.ToUnixTimeSeconds() / 30 - 1);
        Assert.NotNull(Totp.Verify(secret, code, now, 1));
        Assert.Null(Totp.Verify(secret, code, now, 0));
        Assert.Null(Totp.Verify(secret, "12345", now, 1));
    }

    [Fact]
    public void Base32_encodes_like_rfc4648()
    {
        Assert.Equal("MZXW6YTBOI", Totp.Base32Encode(Encoding.ASCII.GetBytes("foobar")));
    }

    [Fact]
    public void Radius_password_hiding_is_reversible()
    {
        var auth = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var hidden = RadiusClient.HidePassword(Encoding.UTF8.GetBytes("123456"), "tajne", auth);
        Assert.Equal(16, hidden.Length);
        // dekódovanie: p = c XOR MD5(secret + auth)
        var b = System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes("tajne").Concat(auth).ToArray());
        var plain = hidden.Select((c, i) => (byte)(c ^ b[i])).ToArray();
        Assert.Equal("123456", Encoding.UTF8.GetString(plain).TrimEnd('\0'));
    }

    [Fact]
    public void Radius_packet_has_valid_message_authenticator()
    {
        var auth = new byte[16];
        var pkt = RadiusClient.BuildAccessRequest(7, auth, "tajne", "jano", "123456", "nas");
        Assert.Equal(1, pkt[0]);
        Assert.Equal(pkt.Length, (pkt[2] << 8) | pkt[3]);
        // nájdi atribút 80 a prepočítaj HMAC
        int i = 20;
        while (pkt[i] != 80) i += pkt[i + 1];
        var mac = pkt.AsSpan(i + 2, 16).ToArray();
        var copy = (byte[])pkt.Clone();
        Array.Clear(copy, i + 2, 16);
        Assert.Equal(System.Security.Cryptography.HMACMD5.HashData(Encoding.UTF8.GetBytes("tajne"), copy), mac);
    }

    [Theory]
    [InlineData("EXAMPLE\\jano", "jano", "EXAMPLE", false)]
    [InlineData("jano@example.local", "jano@example.local", null, true)]
    [InlineData("jano", "jano", "DEF", false)]
    public void Parses_user_names(string input, string user, string? domain, bool upn)
    {
        var r = UserNameParser.Parse(input, "DEF");
        Assert.Equal((user, domain, upn), r);
    }

    [Fact]
    public void Short_group_names()
    {
        Assert.Equal("APP-Word", UserNameParser.ShortGroupName("EXAMPLE\\APP-Word"));
        Assert.Equal("APP-Word", UserNameParser.ShortGroupName("CN=APP-Word,OU=Groups,DC=example,DC=local"));
    }

    [Fact]
    public void Network_rules()
    {
        var nets = new[] { "10.0.0.0/8", "192.168.1.5" };
        Assert.True(NetworkRules.IsInAny(System.Net.IPAddress.Parse("10.2.3.4"), nets));
        Assert.True(NetworkRules.IsInAny(System.Net.IPAddress.Parse("::ffff:192.168.1.5"), nets));
        Assert.False(NetworkRules.IsInAny(System.Net.IPAddress.Parse("8.8.8.8"), nets));
    }

    [Fact]
    public void Ldap_filter_escaping()
    {
        Assert.Equal(@"a\2a\28b\29\5c", LdapPasswordVerifier.Escape(@"a*(b)\"));
    }
}

public class AppTests
{
    [Fact]
    public void Alias_rules_only_allow_own_prefix()
    {
        Assert.Equal("RSX_Word", AliasRules.Normalize("Word", "RSX_"));
        Assert.True(AliasRules.IsValid("RSX_Word", "RSX_"));
        Assert.False(AliasRules.IsValid("OtherLauncher", "RSX_"));
        Assert.False(AliasRules.IsValid("RSX_", "RSX_"));
        Assert.False(AliasRules.IsValid("RSX_a b", "RSX_"));
    }

    [Fact]
    public void Rdp_file_contains_smartcard_and_gateway()
    {
        var app = new AppDefinition { Name = "Ambulancia", Alias = "RSX_Amb", ExePath = "c:\\a.exe", RequiresSmartCard = true };
        var sys = new SystemSettings { RdpHost = "srv01", NativeRdpHost = "rds.example.sk", GatewayHost = "gw.example.sk" };
        var rdp = RdpFileBuilder.Build(app, sys, "jano", "EXAMPLE");
        Assert.Contains("full address:s:rds.example.sk:3389", rdp);
        Assert.Contains("remoteapplicationprogram:s:||RSX_Amb", rdp);
        Assert.Contains("redirectsmartcards:i:1", rdp);
        Assert.Contains("gatewayhostname:s:gw.example.sk", rdp);
        Assert.Contains("username:s:EXAMPLE\\jano", rdp);
    }

    [Fact]
    public void Detects_image_types()
    {
        Assert.Equal("image/png", Api.AdminApi.DetectImage(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }));
        Assert.Equal("image/svg+xml", Api.AdminApi.DetectImage(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>")));
        Assert.Null(Api.AdminApi.DetectImage(Encoding.UTF8.GetBytes("<html><script>")));
    }
}
