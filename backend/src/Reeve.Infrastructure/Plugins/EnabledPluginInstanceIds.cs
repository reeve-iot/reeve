using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal interface IEnabledPluginInstanceIds
{
    Task<IReadOnlyList<Guid>> ReadAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed class EfEnabledPluginInstanceIds(IServiceScopeFactory scopes) : IEnabledPluginInstanceIds
{
    public async Task<IReadOnlyList<Guid>> ReadAsync(string pluginTypeId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var pluginTypeIdKey = pluginTypeId.Trim().ToLowerInvariant();
        var enabled = await db.PluginInstances
            .AsNoTracking()
            .Where(p => p.PluginTypeId.Trim().ToLower() == pluginTypeIdKey && p.IsEnabled)
            .Select(p => p.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return enabled;
    }
}
