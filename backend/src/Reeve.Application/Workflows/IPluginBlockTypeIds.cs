namespace Reeve.Application.Workflows;

public interface IPluginBlockTypeIds
{
    Task<IReadOnlySet<string>> ReadAsync(string pluginTypeId, CancellationToken cancellationToken);
}
