using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Secrets;
using Reeve.Contracts;

namespace Reeve.Infrastructure.Secrets;

public sealed class SecretProviderHealthRefreshHostedService(
    ISecretProviderRegistry providers,
    SecretProviderHealthSnapshot snapshot,
    TimeProvider timeProvider,
    ILogger<SecretProviderHealthRefreshHostedService> logger) : BackgroundService
{
    internal static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ProviderTimeout = TimeSpan.FromSeconds(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, timeProvider, stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(RefreshInterval, timeProvider);
            do
            {
                await RefreshAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAll(providers.Providers.Select(provider => CheckProviderAsync(provider, cancellationToken)))
            .ConfigureAwait(false);
    }

    private async Task CheckProviderAsync(ISecretProvider provider, CancellationToken stoppingToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            var check = provider.CheckHealthAsync(linked.Token);
            bool healthy;
            try
            {
                healthy = await check.WaitAsync(ProviderTimeout, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (TimeoutException) when (!stoppingToken.IsCancellationRequested)
            {
                await linked.CancelAsync().ConfigureAwait(false);
                _ = check.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                snapshot.Set(provider.Id, SecretProviderHealthStatuses.Degraded, "health check timed out", timeProvider.GetUtcNow());
                return;
            }
            snapshot.Set(provider.Id, healthy ? SecretProviderHealthStatuses.Healthy : SecretProviderHealthStatuses.Degraded,
                healthy ? null : provider.HealthFailure ?? "health check failed", timeProvider.GetUtcNow());
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Health check failed for secret provider {ProviderId}.", provider.Id);
            snapshot.Set(provider.Id, SecretProviderHealthStatuses.Degraded, exception.Message, timeProvider.GetUtcNow());
        }
    }
}
