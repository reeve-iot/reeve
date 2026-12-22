namespace Reeve.Application.Workflows;

public interface IPluginBlockTypeIds
{
    IReadOnlySet<string> Read(string pluginTypeId);
}
