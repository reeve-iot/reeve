using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceLifecycleWriter
{
    Task<bool> MarkDeletionAsync(Guid instanceId, string holder, CancellationToken ct);

    Task<bool> ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark, CancellationToken ct);

    Task<bool> BeginDeletingAsync(Guid instanceId, string holder, DateTimeOffset now, CancellationToken ct);

    Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, string holder, DateTimeOffset now, CancellationToken ct);

    Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);

    Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);
}

public sealed class PluginInstanceLifecycleWriter(ReeveDbContext dbContext) : IPluginInstanceLifecycleWriter
{
    public async Task<bool> MarkDeletionAsync(Guid instanceId, string holder, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DeletionHolder, holder), ct) > 0;

    public async Task<bool> ClearDeletionMarkAsync(Guid instanceId, string holder, string? priorMark, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletionHolder == holder && row.DeletingSinceUtc == null)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DeletionHolder, priorMark), ct) > 0;

    public async Task<bool> BeginDeletingAsync(Guid instanceId, string holder, DateTimeOffset now, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.DeletingSinceUtc, entity => entity.DeletingSinceUtc ?? now)
                .SetProperty(entity => entity.DeletionCause, (string?)null)
                .SetProperty(entity => entity.DeletionHolder, holder)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;

    public async Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, string holder, DateTimeOffset now, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.DeletionCause, cause)
                .SetProperty(entity => entity.DeletionHolder, entity => entity.DeletionHolder == holder ? null : entity.DeletionHolder)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;

    public async Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        var enabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletingSinceUtc == null)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, true)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (enabled)
            return;
        var exists = await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId, ct);
        throw exists ? new PluginInstanceDeletingException(instanceId) : new PluginInstanceNotFoundException(instanceId);
    }

    public async Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        var disabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (!disabled)
            throw new PluginInstanceNotFoundException(instanceId);
    }
}
