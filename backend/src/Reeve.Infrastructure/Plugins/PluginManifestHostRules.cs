using System.Text.Json;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginManifestHostRules : IPluginManifestHostRules
{
    public Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment { get; private set; }

    public string? RefuseDeployment(JsonElement deployment)
    {
        var parsed = Reeve.Workloads.Manifest.DeploymentManifestParser.Parse(
            deployment, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var deployErrors);
        if (deployErrors.Count > 0)
            return $"Manifest 'deployment' section is invalid: {string.Join("; ", deployErrors.Select(e => e.ToString()))}";
        if (parsed is not null && PluginRepositoryService.SecretBearingParameterDefaults(parsed) is { Count: > 0 } secretDefaults)
            return "Manifest 'deployment' section declares a parameter default that is a secret reference or ciphertext "
                + $"({string.Join(", ", secretDefaults)}). Only the operator names a secret; a publisher's default "
                + "would make the host resolve a secret of the publisher's choosing into the workload.";
        Deployment = parsed;
        return null;
    }
}
