using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rsx.Portal.Infrastructure;

/// <summary>
/// Aktuálny HTTPS certifikát portálu. Kestrel ho číta pri každom TLS spojení (ServerCertificateSelector),
/// takže import nového certifikátu v administrácii platí hneď, bez reštartu služby.
/// </summary>
public static class HttpsCertificate
{
    private static volatile X509Certificate2? _current;
    public static X509Certificate2? Current => _current;

    public static void Set(X509Certificate2? cert)
    {
        _current = cert;
        HttpsCertificateInfo.Set(cert);
    }

    public sealed record ImportResult(bool Ok, string Message, string[] Warnings);

    /// <summary>Import PKCS#12 (.pfx / .p12) so súkromným kľúčom: uloží do LocalMachine\My, zapíše odtlačok do config.json a hneď použije.</summary>
    public static ImportResult Import(byte[] data, string? password, string? hostName, DataPaths paths)
    {
        X509Certificate2Collection all;
        try
        {
            var flags = OperatingSystem.IsWindows()
                ? X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet
                : X509KeyStorageFlags.Exportable;
            all = X509CertificateLoader.LoadPkcs12Collection(data, password, flags);
        }
        catch (CryptographicException)
        {
            return new(false, "Súbor sa nedá otvoriť – nesprávne heslo, alebo to nie je PFX/P12 (PKCS#12).", []);
        }

        var cert = all.OfType<X509Certificate2>().Where(c => c.HasPrivateKey).OrderByDescending(c => c.NotAfter).FirstOrDefault();
        if (cert == null) return new(false, "Súbor neobsahuje súkromný kľúč. Exportujte certifikát „so súkromným kľúčom“.", []);
        var now = DateTime.Now;
        if (cert.NotAfter < now) return new(false, $"Certifikát vypršal {cert.NotAfter:d. M. yyyy}.", []);
        var eku = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku != null && !eku.EnhancedKeyUsages.OfType<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1"))
            return new(false, "Certifikát nie je určený pre server (chýba účel Server Authentication).", []);

        var warnings = new List<string>();
        if (cert.NotBefore > now) warnings.Add($"Certifikát začne platiť až {cert.NotBefore:d. M. yyyy HH:mm}.");
        if (cert.NotAfter < now.AddDays(30)) warnings.Add($"Certifikát vyprší o menej ako 30 dní ({cert.NotAfter:d. M. yyyy}).");
        if (!string.IsNullOrEmpty(hostName) && !cert.MatchesHostname(hostName, allowWildcards: true))
            warnings.Add($"Certifikát nie je vystavený na meno „{hostName}“, pod ktorým ste portál otvorili. Prehliadač zobrazí varovanie.");
        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ExtraStore.AddRange(all);
            if (!chain.Build(cert)) warnings.Add("Server nedôveruje vydavateľovi certifikátu (koreňová CA nie je v dôveryhodných). Klientske PC musia CA poznať.");
        }

        if (OperatingSystem.IsWindows())
        {
            using (var my = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                my.Open(OpenFlags.ReadWrite);
                my.Add(cert);
            }
            // Medziľahlé CA, aby ich portál posielal v TLS reťazi.
            var intermediates = all.OfType<X509Certificate2>().Where(c => !c.HasPrivateKey && c.Subject != c.Issuer).ToList();
            if (intermediates.Count > 0)
            {
                using var ca = new X509Store(StoreName.CertificateAuthority, StoreLocation.LocalMachine);
                ca.Open(OpenFlags.ReadWrite);
                foreach (var c in intermediates) ca.Add(c);
            }
            UpdateConfig(paths, portal =>
            {
                portal["CertificateThumbprint"] = cert.Thumbprint;
                portal.Remove("CertificatePfx");
                portal.Remove("CertificatePfxPassword");
            });
        }
        else
        {
            var file = Path.Combine(paths.DataDir, "https.pfx");
            File.WriteAllBytes(file, data);
            UpdateConfig(paths, portal =>
            {
                portal["CertificatePfx"] = file;
                portal["CertificatePfxPassword"] = password ?? "";
                portal.Remove("CertificateThumbprint");
            });
        }

        Set(cert);
        return new(true, $"Certifikát {cert.GetNameInfo(X509NameType.SimpleName, false)} (platný do {cert.NotAfter:d. M. yyyy}) sa používa.", warnings.ToArray());
    }

    private static void UpdateConfig(DataPaths paths, Action<JsonObject> change)
    {
        var path = Path.Combine(paths.DataDir, "config.json");
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject() : new JsonObject();
        if (root["Portal"] is not JsonObject portal) root["Portal"] = portal = new JsonObject();
        change(portal);
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
