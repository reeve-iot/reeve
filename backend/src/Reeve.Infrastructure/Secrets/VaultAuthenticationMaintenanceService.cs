using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public sealed class VaultAuthenticationMaintenanceService(
    IEnumerable<ISecretProvider> providers,
    ILogger<VaultAuthenticationMaintenanceService> logger) : BackgroundService
{
    private readonly VaultSecretProvider[] vaults = providers.OfType<VaultSecretProvider>().ToArray();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            foreach (var vault in vaults)
            {
                try { await vault.MaintainAuthenticationAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception exception) { logger.LogWarning(exception, "Authentication maintenance failed for secret provider {ProviderId}.", vault.Id); }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
