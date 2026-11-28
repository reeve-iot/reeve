namespace Reeve.Infrastructure.Plugins.Runtime;

public interface IPluginRuntimeState
{
    TypeRuntimeState Read(string pluginTypeId);

    IReadOnlyList<TypeRuntimeState> ReadAll();

    Task PublishNowAsync(string pluginTypeId, CancellationToken cancellationToken = default);
}
