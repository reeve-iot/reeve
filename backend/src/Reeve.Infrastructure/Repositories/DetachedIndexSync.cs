using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Auditing;

namespace Reeve.Infrastructure.Repositories;

internal sealed class DetachedIndexSync(
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime lifetime,
    ILogger<DetachedIndexSync> logger)
{
    public Task RunAsync(Guid userId, Guid indexId, CancellationToken requestToken)
    {
        var work = Task.Run(() => SyncAndAuditAsync(userId, indexId, requestToken), CancellationToken.None);
        return work.WaitAsync(requestToken);
    }

    private async Task SyncAndAuditAsync(Guid userId, Guid indexId, CancellationToken requestToken)
    {
        try
        {
            var stopping = lifetime.ApplicationStopping;
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ResourceIndexSyncService>().SyncAsync(indexId, stopping).ConfigureAwait(false);
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>()
                .WriteAsync(new AuditEntry(userId, "resource_index.synced", "ResourceIndex", indexId, null), stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (requestToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Sync of resource index {IndexId} failed after its request went away.", indexId);
        }
    }
}
