using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins;

internal sealed class EfPluginGrantStore(IServiceScopeFactory scopeFactory) : IPluginGrantStore
{
    public async Task<(IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?> LoadAsync(
        Guid repositoryId, string pluginTypeId, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var grant = Reeve.Domain.Entities.DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.AsNoTracking()
                .Where(g => g.RepositoryId == repositoryId).ToListAsync(ct).ConfigureAwait(false),
            repositoryId, pluginTypeId);
        return grant is null ? null : (grant.GrantedCodes(), grant.GrantedDeviceTypes(), grant.GrantedHosts());
    }
}
