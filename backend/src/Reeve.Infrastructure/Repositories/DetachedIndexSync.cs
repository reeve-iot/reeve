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
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, Task> running = [];

    public Task RunAsync(Guid userId, Guid indexId, CancellationToken requestToken)
    {
        Task work;
        lock (gate)
        {
            if (!running.TryGetValue(indexId, out work!))
            {
                work = Task.Run(() => SyncAndAuditAsync(userId, indexId), CancellationToken.None);
                running[indexId] = work;
                _ = work.ContinueWith(
                    finished => Complete(indexId, finished),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        return work.WaitAsync(requestToken);
    }

    private void Complete(Guid indexId, Task finished)
    {
        lock (gate)
        {
            running.Remove(indexId);
        }

        if (finished.Exception is { } failure)
        {
            logger.LogWarning(failure.GetBaseException(), "Sync of resource index {IndexId} failed.", indexId);
        }
    }

    private async Task SyncAndAuditAsync(Guid userId, Guid indexId)
    {
        var stopping = lifetime.ApplicationStopping;
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ResourceIndexSyncService>().SyncAsync(indexId, stopping).ConfigureAwait(false);
        await scope.ServiceProvider.GetRequiredService<IAuditWriter>()
            .WriteAsync(new AuditEntry(userId, "resource_index.synced", "ResourceIndex", indexId, null), stopping).ConfigureAwait(false);
    }
}
