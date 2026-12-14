using Reeve.PluginAbstractions;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IPluginDataFrameRouter
{
    IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId);

    bool IsInstanceLoaded(Guid pluginInstanceId);

    IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId);

    IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId);

    string? GetPluginVersion(Guid pluginInstanceId);

    PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId);

    bool IsSingleCopy(Guid pluginInstanceId) => false;

    ValueTask<string?> UnreachableAsync(Guid pluginInstanceId, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
}

public sealed class NoPluginDataFrameRouter : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

    public bool IsInstanceLoaded(Guid pluginInstanceId) => true;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;

    public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) => null;

    public string? GetPluginVersion(Guid pluginInstanceId) => null;

    public PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) => null;

    public ValueTask<string?> UnreachableAsync(Guid pluginInstanceId, CancellationToken cancellationToken) => ValueTask.FromResult<string?>(null);
}
