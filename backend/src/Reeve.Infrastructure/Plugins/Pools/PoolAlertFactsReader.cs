using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.Supervision;

namespace Reeve.Infrastructure.Plugins.Pools;

internal sealed class PoolAlertFactsReader(
    IServiceScopeFactory scopes, IConfigView<DeploymentState> deployments, IPoolMembership membership, PooledProxies proxies,
    TimeProvider time) : IPoolAlertFacts
{
    public async Task<PoolAlertFacts> ReadAsync(CancellationToken cancellationToken)
    {
        var deployment = deployments.Current;
        var starting = proxies.Starting();
        var names = await NamesAsync([.. starting.Values.SelectMany(ids => ids)], cancellationToken).ConfigureAwait(false);
        var facts = new List<ConnectingPoolFact>(deployment.Pools.Length);
        foreach (var pool in deployment.Pools.OrderBy(pool => pool.Id, StringComparer.Ordinal))
        {
            var stopped = pool.ApplicationId is { } applicationId && deployment.Application(applicationId) is { IsEnabled: false };
            facts.Add(new ConnectingPoolFact(pool.Id, pool.RequiredProcesses, pool.Replicas,
                pool.RequiredProcesses > 0 && !stopped ? await ActiveSilosAsync(pool.Id, cancellationToken).ConfigureAwait(false) : null)
            {
                Stopped = stopped,
                StartingInstances = [.. starting.GetValueOrDefault(pool.Id, []).Select(names.GetValueOrDefault).OfType<string>().Order(StringComparer.OrdinalIgnoreCase)],
            });
        }

        return new PoolAlertFacts(facts);
    }

    private async Task<Dictionary<Guid, string>> NamesAsync(List<Guid> instanceIds, CancellationToken cancellationToken)
    {
        if (instanceIds.Count == 0)
        {
            return [];
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstances.AsNoTracking()
            .Where(instance => instanceIds.Contains(instance.Id))
            .ToDictionaryAsync(instance => instance.Id, instance => instance.DisplayName, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PoolSilos> ActiveSilosAsync(string poolId, CancellationToken cancellationToken)
    {
        try
        {
            var table = await membership.ReadAllAsync(poolId, cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow().UtcDateTime;
            return new PoolSilos.Counted(table.Members.Count(member => PoolSiloLiveness.IsAlive(member.Item1, now)));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new PoolSilos.Unreadable();
        }
    }
}
