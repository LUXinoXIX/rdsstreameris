using Microsoft.Win32;

namespace Rsx.PrintAgent;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Jedna inštancia na používateľa/reláciu.
        using var mutex = new Mutex(true, @"Local\RsxPrintAgent", out bool first);
        if (!first) return;

        ApplicationConfiguration.Initialize();
        var settings = AgentSettings.Load();
        using var tray = new TrayContext(settings);
        Application.Run(tray);
    }
}

/// <summary>Nastavenia: HKLM (inštalátor) + HKCU (výber tlačiarne používateľom).</summary>
internal sealed class AgentSettings
{
    public const string Key = @"SOFTWARE\RSX\PrintAgent";
    public int Port { get; init; } = 47631;
    public List<string> AllowedOrigins { get; init; } = new();
    public string? PortalUrl { get; init; }
    public string? Printer { get; set; }
    /// <summary>Sprístupniť čítačku kariet stránke portálu (HKLM SmartCard = 0 vypne).</summary>
    public bool SmartCard { get; init; } = true;

    public static AgentSettings Load()
    {
        using var lm = Registry.LocalMachine.OpenSubKey(Key);
        using var cu = Registry.CurrentUser.OpenSubKey(Key);
        var portal = lm?.GetValue("PortalUrl") as string;
        var origins = (portal ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(NormalizeOrigin).Where(o => o != null).Select(o => o!).ToList();
        return new AgentSettings
        {
            Port = lm?.GetValue("Port") is int p && p > 0 ? p : 47631,
            AllowedOrigins = origins,
            PortalUrl = (portal ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(),
            Printer = cu?.GetValue("Printer") as string ?? lm?.GetValue("Printer") as string,
            SmartCard = lm?.GetValue("SmartCard") is not int sc || sc != 0,
        };
    }

    public void SavePrinter(string? printer)
    {
        Printer = printer;
        using var cu = Registry.CurrentUser.CreateSubKey(Key);
        if (string.IsNullOrEmpty(printer)) cu.DeleteValue("Printer", false);
        else cu.SetValue("Printer", printer);
    }

    public static string? NormalizeOrigin(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return null;
        return u.IsDefaultPort ? $"{u.Scheme}://{u.Host}".ToLowerInvariant() : $"{u.Scheme}://{u.Host}:{u.Port}".ToLowerInvariant();
    }
}
