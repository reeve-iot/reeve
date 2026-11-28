using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

public sealed class EfPluginInstanceNames(IServiceScopeFactory scopeFactory) : IPluginInstanceNames
{
    public async Task<IReadOnlyDictionary<Guid, string>> ResolveAsync(IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var ids = instanceIds.ToArray();
        return await db.PluginInstances.AsNoTracking().Where(instance => ids.Contains(instance.Id))
            .ToDictionaryAsync(instance => instance.Id, instance => instance.DisplayName, cancellationToken).ConfigureAwait(false);
    }
}
