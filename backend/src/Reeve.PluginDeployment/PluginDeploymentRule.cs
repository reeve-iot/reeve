using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.PluginDeployment;

public static class PluginDeploymentRule
{
    private const string SecretReferencePrefix = "ref:";
    private const string StoredCiphertextPrefix = "enc:";

    public static string? Refuse(JsonElement section, out DeploymentManifest? deployment)
    {
        deployment = null;
        var parsed = DeploymentManifestParser.Parse(section, ReeveManifestExtensionValidator.Registered, out var deployErrors);
        if (deployErrors.Count > 0)
            return $"Manifest 'deployment' section is invalid: {string.Join("; ", deployErrors.Select(e => e.ToString()))}";
        if (parsed is not null && SecretBearingParameterDefaults(parsed) is { Count: > 0 } secretDefaults)
            return "Manifest 'deployment' section declares a parameter default that is a secret reference or ciphertext "
                + $"({string.Join(", ", secretDefaults)}). Only the operator names a secret; a publisher's default "
                + "would make the host resolve a secret of the publisher's choosing into the workload.";
        deployment = parsed;
        return null;
    }

    private static IReadOnlyList<string> SecretBearingParameterDefaults(DeploymentManifest deployment)
        => deployment.Workloads
            .SelectMany(workload => workload.Parameters
                .Where(parameter => parameter.Default is { } value
                    && (value.Trim().StartsWith(SecretReferencePrefix, StringComparison.Ordinal)
                        || value.Trim().StartsWith(StoredCiphertextPrefix, StringComparison.Ordinal)))
                .Select(parameter => $"{workload.Id}.{parameter.Name}"))
            .ToArray();
}
