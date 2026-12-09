using System.Net.Sockets;
using Rsx.Portal.Auth;

namespace Rsx.Portal.Infrastructure;

/// <summary>Údržba: čistí pamäť hesiel od nečinných relácií.</summary>
public sealed class MaintenanceService(CredentialVault vault) : BackgroundService
{
    public static async Task<bool> ProbeAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            vault.Cleanup();
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
    }
}
