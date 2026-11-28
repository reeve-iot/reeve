using System.Text.Json;
using Reeve.Application.Plugins;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Plugins.Workloads;

internal static class BundledDeploymentManifestReader
{
    public static DeploymentManifest? Parse(
        string? deploymentJson, IReadOnlyList<IWorkloadExtensionValidator> extensionValidators)
    {
        if (string.IsNullOrWhiteSpace(deploymentJson))
        {
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(deploymentJson);
        }
        catch (JsonException ex)
        {
            throw new PluginInstallFailedException(
                "invalid_manifest",
                $"Bundled plugin 'deployment' section is not valid JSON: {ex.Message}",
                ex);
        }

        using (doc)
        {
            var manifest = DeploymentManifestParser.Parse(doc.RootElement, extensionValidators, out var errors);
            if (errors.Count > 0)
            {
                throw new PluginInstallFailedException(
                    "invalid_manifest",
                    $"Bundled plugin 'deployment' section is invalid: {string.Join("; ", errors.Select(e => e.ToString()))}");
            }

            return manifest;
        }
    }
}
