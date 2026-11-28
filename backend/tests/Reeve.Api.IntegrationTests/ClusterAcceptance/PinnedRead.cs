using Microsoft.Extensions.DependencyInjection;
using Reeve.Cluster;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class PinnedRead
{
    public static T Read<TState, T>(IServiceProvider host, string aggregateType, Func<TState, T> read)
        where TState : class
    {
        var accessor = host.GetRequiredService<IClusterScopeAccessor>();
        using (accessor.BeginUnitOfWork())
        {
            var generation = host.GetRequiredService<IClusterGenerations>().TryPin()
                ?? throw new InvalidOperationException("The host serves no generation, so it cannot answer a read.");
            return read(generation.Get<TState>(aggregateType));
        }
    }
}
