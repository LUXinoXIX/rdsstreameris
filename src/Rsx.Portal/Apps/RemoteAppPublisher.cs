using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using Rsx.Portal.Infrastructure;

namespace Rsx.Portal.Apps;

/// <summary>
/// Publikuje RemoteApp zápisom do TSAppAllowList (samostatný RD Session Host bez Connection Brokera).
/// Pracuje VÝHRADNE s kľúčmi, ktorých názov začína nakonfigurovaným prefixom (predvolene RSX_).
/// Iné položky (napr. alias iného launchera) nikdy nečíta na zápis, nemení ani nemaže.
/// </summary>
public sealed class RemoteAppPublisher(IOptions<PortalOptions> options, ILogger<RemoteAppPublisher> log)
{
    private const string ApplicationsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Terminal Server\TSAppAllowList\Applications";

    [SupportedOSPlatformGuard("windows")]
    public bool Enabled => OperatingSystem.IsWindows() && options.Value.PublishRemoteApps;

    public string? Publish(AppDefinition app)
    {
        if (!Enabled) return null;
        if (!AliasRules.IsValid(app.Alias, options.Value.AliasPrefix)) return $"Alias musí začínať prefixom {options.Value.AliasPrefix}.";
        try { PublishWindows(app); return null; }
        catch (Exception ex)
        {
            log.LogError(ex, "Publikovanie RemoteApp {Alias} zlyhalo", app.Alias);
            return "Zápis do TSAppAllowList zlyhal: " + ex.Message;
        }
    }

    public string? Unpublish(string alias)
    {
        if (!Enabled) return null;
        if (!AliasRules.IsValid(alias, options.Value.AliasPrefix)) return null; // cudzie položky nikdy nemažeme
        try { UnpublishWindows(alias); return null; }
        catch (Exception ex)
        {
            log.LogError(ex, "Odstránenie RemoteApp {Alias} zlyhalo", alias);
            return ex.Message;
        }
    }

    /// <summary>Zoznam vlastných položiek (s prefixom) – pre kontrolu v admine.</summary>
    public List<string> ListOwn()
    {
        if (!Enabled) return new();
        return ListOwnWindows();
    }

    [SupportedOSPlatform("windows")]
    private void PublishWindows(AppDefinition app)
    {
        using var apps = Registry.LocalMachine.CreateSubKey(ApplicationsKey, writable: true);
        using var key = apps.CreateSubKey(app.Alias, writable: true);
        key.SetValue("Name", app.Name, RegistryValueKind.String);
        key.SetValue("Path", app.ExePath, RegistryValueKind.String);
        key.SetValue("VPath", app.ExePath, RegistryValueKind.String);
        key.SetValue("IconPath", app.ExePath, RegistryValueKind.String);
        key.SetValue("IconIndex", 0, RegistryValueKind.DWord);
        // 1 = povoliť ľubovoľné argumenty (portál posiela remote-app-args).
        key.SetValue("CommandLineSetting", 1, RegistryValueKind.DWord);
        key.SetValue("RequiredCommandLine", app.Arguments ?? "", RegistryValueKind.String);
        key.SetValue("ShowInTSWA", 0, RegistryValueKind.DWord);
        key.SetValue("SecurityDescriptor", "", RegistryValueKind.String);
        key.SetValue("RsxManaged", 1, RegistryValueKind.DWord);
        log.LogInformation("RemoteApp {Alias} publikovaná ({Path})", app.Alias, app.ExePath);
    }

    [SupportedOSPlatform("windows")]
    private void UnpublishWindows(string alias)
    {
        using var apps = Registry.LocalMachine.OpenSubKey(ApplicationsKey, writable: true);
        if (apps == null) return;
        using (var k = apps.OpenSubKey(alias))
        {
            // Mažeme len to, čo sme sami vytvorili (prefix + značka RsxManaged).
            if (k == null || k.GetValue("RsxManaged") is not int m || m != 1) return;
        }
        apps.DeleteSubKeyTree(alias, throwOnMissingSubKey: false);
        log.LogInformation("RemoteApp {Alias} odstránená", alias);
    }

    [SupportedOSPlatform("windows")]
    private List<string> ListOwnWindows()
    {
        using var apps = Registry.LocalMachine.OpenSubKey(ApplicationsKey);
        return apps?.GetSubKeyNames().Where(n => n.StartsWith(options.Value.AliasPrefix, StringComparison.OrdinalIgnoreCase)).ToList() ?? new();
    }
}

/// <summary>.rdp súbor pre aplikácie s čítačkou kariet (cesta A – natívny RDP klient cez RD Gateway).</summary>
public sealed class RdpFileBuilder(IOptions<PortalOptions> options, ILogger<RdpFileBuilder> log)
{
    public static string Build(AppDefinition app, SystemSettings sys, string username, string? domain)
    {
        var host = string.IsNullOrWhiteSpace(sys.NativeRdpHost) ? sys.RdpHost : sys.NativeRdpHost!;
        var sb = new StringBuilder();
        void L(string line) => sb.Append(line).Append("\r\n");
        L($"full address:s:{host}:{sys.RdpPort}");
        L("remoteapplicationmode:i:1");
        L($"remoteapplicationname:s:{app.Name}");
        L($"remoteapplicationprogram:s:||{app.Alias}");
        L($"alternate shell:s:||{app.Alias}");
        if (!string.IsNullOrWhiteSpace(app.Arguments)) L($"remoteapplicationcmdline:s:{app.Arguments}");
        L("disableremoteappcapscheck:i:1");
        L("redirectsmartcards:i:1");
        L("redirectprinters:i:1");
        L("redirectclipboard:i:1");
        L("drivestoredirect:s:");
        L("audiomode:i:0");
        L("devicestoredirect:s:");
        L("authentication level:i:2");
        L("prompt for credentials:i:0");
        L("promptcredentialonce:i:1");
        L("use multimon:i:1");
        L("span monitors:i:1");
        L($"username:s:{(string.IsNullOrEmpty(domain) ? username : domain + "\\" + username)}");
        if (!string.IsNullOrWhiteSpace(sys.GatewayHost))
        {
            L($"gatewayhostname:s:{sys.GatewayHost}");
            L("gatewayusagemethod:i:1");
            L("gatewaycredentialssource:i:0");
            L("gatewayprofileusagemethod:i:1");
            L("gatewaybrokeringtype:i:0");
        }
        else
        {
            L("gatewayusagemethod:i:0");
        }
        return sb.ToString();
    }

    /// <summary>Podpíše .rdp cez rdpsign.exe, ak je nastavený certifikát (len Windows). Inak vráti nepodpísaný.</summary>
    public string SignIfConfigured(string content)
    {
        var thumb = options.Value.RdpSigningThumbprint;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(thumb)) return content;
        var tmp = Path.Combine(Path.GetTempPath(), $"rsx-{Guid.NewGuid():N}.rdp");
        try
        {
            File.WriteAllText(tmp, content, Encoding.Unicode);
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "rdpsign.exe"), $"/sha256 {thumb} \"{tmp}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit(15000) || p.ExitCode != 0)
            {
                log.LogWarning("rdpsign zlyhal: {Out}", p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd());
                return content;
            }
            return File.ReadAllText(tmp);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Podpis .rdp zlyhal");
            return content;
        }
        finally { try { File.Delete(tmp); } catch { } }
    }
}
