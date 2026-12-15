using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Pools.External;

namespace Reeve.Api.IntegrationTests;

internal static class DeployedPoolRows
{
    public static (PluginPool Pool, string Token) New(IServiceProvider services, string poolId, string name, int requiredProcesses = PluginPool.DefaultRequiredProcesses)
    {
        var token = PoolTokens.Generate();
        var pool = PluginPool.ForApplication(
            poolId, name, token.Hash, services.GetRequiredService<PoolTokenProtector>().Protect(token), Guid.NewGuid(), DateTimeOffset.UtcNow);
        pool.SetRequiredProcesses(requiredProcesses);
        return (pool, token.Raw);
    }
}
