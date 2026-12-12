using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Pools.External;

public static class ExtraPoolsBootCheck
{
    public static async Task EnforceAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var pools = services.GetRequiredService<IOptions<PluginPoolsOptions>>().Value;
        var launches = services.GetRequiredService<PoolLaunches>();
        if (services.GetRequiredService<IOwnershipCoordinationMode>().IsClustered && pools.EgressProxy is { IsSet: true })
        {
            throw new InvalidOperationException(
                "This host is clustered and Plugins:Pools:EgressProxy is set. A clustered host does not offer the egress proxy to the pools that connect from outside, "
                + "so a type that uses network egress could not run in one: remove the Plugins:Pools:EgressProxy section, or unset Coordination:Clustered.");
        }

        if (!launches.LaunchesDefault && pools.Default.Token is { } token)
        {
            await EnforceDefaultTokenAsync(services, token, cancellationToken);
        }
    }

    private static async Task EnforceDefaultTokenAsync(IServiceProvider services, string token, CancellationToken cancellationToken)
    {
        var hash = PoolTokens.Hash(token);
        using var scope = services.CreateScope();
        var shared = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginPools
            .AsNoTracking()
            .Where(pool => pool.TokenHash == hash)
            .OrderBy(pool => pool.Id)
            .Select(pool => pool.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (shared is not null)
        {
            throw new InvalidOperationException(PoolTokens.SharedWithDefault($"The pool '{shared}'"));
        }
    }
}
