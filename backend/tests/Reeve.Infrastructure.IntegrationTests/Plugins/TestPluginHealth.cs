using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

internal static class TestPluginHealth
{
    public static IPluginHealthView Local(IPluginInstanceManager manager, string replicaId = "test-replica") => new LocalView(manager, replicaId);

    private sealed class LocalView(IPluginInstanceManager manager, string replicaId) : IPluginHealthView
    {
        public Task<IReadOnlyDictionary<Guid, ComposedPluginHealth>> ReadAsync(IReadOnlyCollection<PluginInstance> instances, CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<Guid, ComposedPluginHealth> result = instances.ToDictionary(instance => instance.Id, instance =>
                manager.GetHealth(instance.Id) is { } health
                    ? new ComposedPluginHealth(health.Status, health.Message, replicaId)
                    : new ComposedPluginHealth(PluginHealthStatus.Unknown, null, replicaId));
            return Task.FromResult(result);
        }
    }
}
