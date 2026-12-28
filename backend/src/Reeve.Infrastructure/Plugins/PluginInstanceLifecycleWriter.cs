using Microsoft.EntityFrameworkCore;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceLifecycleWriter
{
    Task<bool> BeginReleasingAsync(Guid instanceId, DateTimeOffset now, DateTimeOffset abandonedBefore, CancellationToken ct);

    Task<bool> BeginDeletingAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);

    Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, DateTimeOffset now, CancellationToken ct);

    Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);

    Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct);
}

public sealed class PluginInstanceLifecycleWriter(ReeveDbContext dbContext) : IPluginInstanceLifecycleWriter
{
    public async Task<bool> BeginReleasingAsync(Guid instanceId, DateTimeOffset now, DateTimeOffset abandonedBefore, CancellationToken ct) =>
        await dbContext.PluginInstances
            .Where(row => row.Id == instanceId && row.IsEnabled && (row.DeletingSinceUtc == null || row.DeletingSinceUtc < abandonedBefore || row.DeletionCause != null))
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.DeletingSinceUtc, now)
                .SetProperty(entity => entity.DeletionCause, (string?)null)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;

    public async Task<bool> BeginDeletingAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.DeletingSinceUtc, entity => entity.DeletingSinceUtc ?? now)
                .SetProperty(entity => entity.DeletionCause, (string?)null)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;

    public async Task<bool> RecordDeletionCauseAsync(Guid instanceId, string cause, DateTimeOffset now, CancellationToken ct) =>
        await dbContext.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.DeletionCause, cause)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;

    public async Task EnableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        var enabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletingSinceUtc == null)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, true)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (!enabled)
            throw await DeletingOrMissingAsync(instanceId, ct);
    }

    public async Task DisableAsync(Guid instanceId, DateTimeOffset now, CancellationToken ct)
    {
        var disabled = await dbContext.PluginInstances.Where(row => row.Id == instanceId && row.DeletingSinceUtc == null)
            .ExecuteUpdateAsync(row => row
                .SetProperty(entity => entity.IsEnabled, false)
                .SetProperty(entity => entity.UpdatedAtUtc, now), ct) > 0;
        if (!disabled)
            throw await DeletingOrMissingAsync(instanceId, ct);
    }

    private async Task<Exception> DeletingOrMissingAsync(Guid instanceId, CancellationToken ct) =>
        await dbContext.PluginInstances.AsNoTracking().AnyAsync(row => row.Id == instanceId, ct)
            ? new PluginInstanceDeletingException(instanceId)
            : new PluginInstanceNotFoundException(instanceId);
}
