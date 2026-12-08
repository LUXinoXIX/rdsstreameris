using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Rsx.Portal.Auth;
using Rsx.Portal.Data;

namespace Rsx.Portal.Infrastructure;

/// <summary>
/// Stráži guacd: ak neodpovedá a beží lokálne (WSL2), spustí plánovanú úlohu, ktorá ho štartuje.
/// Zároveň čistí pamäť hesiel od nečinných relácií.
/// </summary>
public sealed class GuacdWatchdog(PortalDb db, CredentialVault vault, IOptions<PortalOptions> options, ILogger<GuacdWatchdog> log) : BackgroundService
{
    public static volatile bool LastGuacdOk;
    public static DateTimeOffset? LastCheck;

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
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        int failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                vault.Cleanup();
                var sys = db.GetSettings().System;
                LastGuacdOk = await ProbeAsync(sys.GuacdHost, sys.GuacdPort, stoppingToken);
                LastCheck = DateTimeOffset.UtcNow;
                if (!LastGuacdOk)
                {
                    failures++;
                    log.LogWarning("guacd {Host}:{Port} neodpovedá ({Count}x)", sys.GuacdHost, sys.GuacdPort, failures);
                    var task = options.Value.GuacdWatchdogTask;
                    bool local = sys.GuacdHost is "127.0.0.1" or "localhost" or "::1";
                    if (OperatingSystem.IsWindows() && local && !string.IsNullOrWhiteSpace(task) && failures % 2 == 1)
                    {
                        log.LogInformation("Spúšťam plánovanú úlohu '{Task}'", task);
                        var psi = new ProcessStartInfo("schtasks.exe", $"/Run /TN \"{task}\"") { UseShellExecute = false, CreateNoWindow = true };
                        using var p = Process.Start(psi);
                        p?.WaitForExit(10000);
                    }
                }
                else failures = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Watchdog chyba");
            }
            await Task.Delay(TimeSpan.FromSeconds(60), stoppingToken);
        }
    }
}
