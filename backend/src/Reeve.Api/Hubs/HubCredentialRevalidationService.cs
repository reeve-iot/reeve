namespace Reeve.Api.Hubs;

using Microsoft.Extensions.Options;
using Reeve.Application.Authentication;

public sealed class HubCredentialRevalidationOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(60);
}

public sealed class HubCredentialRevalidationHostedService(
    IServiceScopeFactory scopeFactory,
    IOptions<HubCredentialRevalidationOptions> options,
    TimeProvider timeProvider,
    SocketAccessRecheckService accessRecheck,
    ILogger<HubCredentialRevalidationHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var timer = timeProvider.CreateTimer(_ => tick.TrySetResult(), null, options.Value.Interval, Timeout.InfiniteTimeSpan);
            using var cancellation = stoppingToken.Register(() => tick.TrySetCanceled(stoppingToken));
            try { await tick.Task; }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            accessRecheck.Request();
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<HubCredentialRevalidationService>().RunTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception) { logger.LogError("Hub credential revalidation scheduler tick failed ({ExceptionType}).", exception.GetType().Name); }
        }
    }
}

public sealed class HubCredentialRevalidationService(
    CredentialConnectionRegistry registry,
    IHubCredentialStateSource source,
    ILogger<HubCredentialRevalidationService> logger)
{
    public async Task RunTickAsync(CancellationToken cancellationToken = default)
    {
        var connections = registry.Snapshot();
        if (connections.Count == 0) return;

        IReadOnlySet<HubCredential> live;
        try
        {
            live = await source.ReadLiveAsync(connections.Select(connection => connection.Credential).Distinct().ToArray(), cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("The sessions and tokens of the open sockets could not be checked ({ExceptionType}); no socket is closed.", exception.GetType().Name);
            return;
        }

        foreach (var (connectionId, credential) in connections)
        {
            if (!live.Contains(credential)) registry.AbortConnection(connectionId);
        }
    }
}
