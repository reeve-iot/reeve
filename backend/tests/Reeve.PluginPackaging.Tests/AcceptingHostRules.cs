using System.Text.Json;

namespace Reeve.PluginPackaging.Tests;

internal sealed class AcceptingHostRules : IPluginManifestHostRules
{
    public List<string> Calls { get; } = [];

    public string? DeploymentRefusal { get; init; }

    public string? RefuseDeployment(JsonElement deployment)
    {
        Calls.Add("deployment");
        return DeploymentRefusal;
    }
}
