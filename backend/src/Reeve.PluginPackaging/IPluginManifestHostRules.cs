using System.Text.Json;

namespace Reeve.PluginPackaging;

public interface IPluginManifestHostRules
{
    string? RefuseDeployment(JsonElement deployment);
}
