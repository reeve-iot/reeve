using Reeve.PluginAbstractions;

namespace Reeve.PluginHost.Envelope;

internal interface IPoolOutputs
{
    Task<IReadOnlyList<PoolOutput>> ListAsync(string pluginTypeId, CancellationToken cancellationToken);
}

internal sealed record PoolOutput(Guid InstanceId, bool IsSink, PluginHealthReport Health);
