using System.Text.Json;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginPackaging;

public interface IPluginManifestHostRules
{
    string? RefuseAbiVersion(string abiVersion);

    string? RefuseHostToken(string token, IReadOnlyList<string> accepted);

    string? RefuseDeployment(JsonElement deployment);

    IReadOnlyList<string> ValidateDeclaredFactory(string pluginTypeId, PluginFactoryDescriptor factory);
}
