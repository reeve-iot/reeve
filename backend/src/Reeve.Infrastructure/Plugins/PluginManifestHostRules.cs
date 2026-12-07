using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.Infrastructure.Plugins;

internal sealed class PluginManifestHostRules : IPluginManifestHostRules
{
    private readonly Dictionary<string, PluginConfigHostMode> configModes = new(StringComparer.OrdinalIgnoreCase);

    public Reeve.Workloads.Abstractions.Contracts.Deployment.DeploymentManifest? Deployment { get; private set; }

    public string? RefuseAbiVersion(string abiVersion) =>
        Wasm.WasmAbi.IsSupportedAbiVersion(abiVersion)
            ? null
            : $"abiVersion '{abiVersion}' is not supported by this host (current ABI {Wasm.WasmAbi.CurrentAbiVersion}; supported = major {Wasm.WasmAbi.CurrentAbiMajor} only).";

    public string? RefuseHostToken(string token, IReadOnlyList<string> accepted)
    {
        if (PluginConfigHostToken.IsConfigToken(token))
        {
            if (!PluginConfigHostToken.TryParse(token, out var configToken, out var fault))
                return $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, fault)}";
            if (PluginConfigHostToken.ConflictsWith(configModes, configToken))
                return $"Manifest 'hosts': {PluginConfigHostToken.Describe(token, PluginConfigHostTokenFault.ConflictingModes)}";
            if (accepted.Contains(token, StringComparer.Ordinal)) return null;
            return accepted.Any(t => string.Equals(t, token, StringComparison.OrdinalIgnoreCase))
                ? $"Manifest 'hosts' names config field token '{token}' twice in different case."
                : null;
        }
        if (PluginHostPatterns.NamesAnAddress(token))
            return $"Manifest 'hosts' entry {PluginHostPatterns.AddressRefusal(token)}";
        if (Security.SsrfHostPattern.TryParse(token) is null)
            return $"Manifest 'hosts' entry '{token}' is not a valid host pattern (expected an exact host, *.example.com, **.example.com, or host:port).";
        return null;
    }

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

    public IReadOnlyList<string> ValidateDeclaredFactory(string pluginTypeId, PluginFactoryDescriptor factory) =>
        PluginManifestValidator.ValidateDeclared(pluginTypeId, factory);
}
