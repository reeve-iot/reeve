using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.ObjectStorage.Migration;

internal sealed class ObjectStorageMigrationJob(
    IServiceScopeFactory scopeFactory,
    ObjectStorageMigrationEngine engine,
    IClusterBus bus,
    ILogger<ObjectStorageMigrationJob> logger) : IOwnedJob, IStorageSwitchStarter
{
    public const string Key = "object-storage-migration";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim trigger = new(initialCount: 0, maxCount: 1);

    public Task StartAsync(CancellationToken ct)
    {
        Trigger();
        return Task.CompletedTask;
    }

    public async Task RunAsync(OwnedContext context, CancellationToken stop)
    {
        using var subscription = bus.Subscribe<ClusterSignal>(
            ClusterChannels.ObjectStorageStateChanged,
            (_, _) =>
            {
                Trigger();
                return Task.CompletedTask;
            });
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await RunOpenSwitchAsync(stop).ConfigureAwait(false);
            }
            catch (Exception exception) when (!stop.IsCancellationRequested)
            {
                logger.LogError(exception, "An object-storage switch could not be run; the next pass tries again.");
            }

            await trigger.WaitAsync(PollInterval, stop).ConfigureAwait(false);
        }
    }

    private async Task RunOpenSwitchAsync(CancellationToken stop)
    {
        Guid id;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var open = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ObjectStorageMigrations
                .AsNoTracking()
                .Where(m => m.Status == ObjectStorageMigrationStatus.Pending || m.Status == ObjectStorageMigrationStatus.Copying)
                .OrderBy(m => m.Sequence)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync(stop)
                .ConfigureAwait(false);
            if (open is null)
            {
                return;
            }

            id = open.Value;
        }

        await engine.RunAsync(id, stop).ConfigureAwait(false);
    }

    private void Trigger()
    {
        try
        {
            trigger.Release();
        }
        catch (SemaphoreFullException)
        {
        }
    }
}
