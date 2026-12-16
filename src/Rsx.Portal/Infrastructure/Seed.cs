using System.Net;
using Microsoft.Extensions.Options;
using Rsx.Portal.Apps;
using Rsx.Portal.Data;

namespace Rsx.Portal.Infrastructure;

public static class Seed
{
    public static void Run(IServiceProvider sp)
    {
        var db = sp.GetRequiredService<PortalDb>();
        var o = sp.GetRequiredService<IOptions<PortalOptions>>().Value;
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Seed");

        if (!db.HasSettings())
        {
            var s = new PortalSettings { System = o.InitialSystem };
            if (string.IsNullOrWhiteSpace(s.System.RdpHost))
            {
                try { s.System.RdpHost = Dns.GetHostEntry("").HostName; } catch { s.System.RdpHost = Environment.MachineName; }
            }
            db.SaveSettings(s);
            log.LogInformation("Vytvorené počiatočné nastavenia (RDP host {Host})", s.System.RdpHost);
        }

        if (db.GetApps().Count == 0)
        {
            var demo = new AppDefinition
            {
                Id = "notepad",
                Name = "Poznámkový blok",
                Description = "Ukážková aplikácia na overenie inštalácie",
                Category = "Nástroje",
                Alias = o.AliasPrefix + "Notepad",
                ExePath = @"C:\Windows\System32\notepad.exe",
                Assignments = o.AdminGroups.Select(g => new AppAssignment { Kind = AssignmentKind.Group, Name = g }).ToList(),
            };
            AppAccess.Normalize(demo);
            db.SaveApp(demo);
            var err = sp.GetRequiredService<RemoteAppPublisher>().Publish(demo);
            if (err != null) log.LogWarning("Ukážkovú aplikáciu sa nepodarilo publikovať: {Err}", err);
        }
    }
}
