using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Workloads.Gateway;

public interface IPluginDataFrameRouter
{
    IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId);

    bool IsInstanceLoaded(Guid pluginInstanceId);

    IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId);
}

public sealed class NoPluginDataFrameRouter : IPluginDataFrameRouter
{
    public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

    public bool IsInstanceLoaded(Guid pluginInstanceId) => true;

    public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;
}
