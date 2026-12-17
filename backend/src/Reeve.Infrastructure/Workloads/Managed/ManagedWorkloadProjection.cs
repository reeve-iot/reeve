using System.Text.Json;
using System.Text.Json.Nodes;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record SecretNotSet(string Provider, string Field);

public static class ManagedWorkloadProjection
{
    public static IReadOnlyCollection<WorkloadProviderId> ConfiguredProviders(DeclaredWorkloadProviders declared)
    {
        var ids = new List<WorkloadProviderId>();
        if (declared.Docker is not null) ids.Add(DockerProvider.Id);
        if (declared.Kubernetes is not null) ids.Add(KubernetesProvider.Id);
        if (declared.Manual is not null) ids.Add(ManualProvider.Id);
        return ids;
    }

    public static IReadOnlyDictionary<WorkloadProviderId, JsonElement> Entries(DeclaredWorkloadProviders declared)
    {
        var entries = new Dictionary<WorkloadProviderId, JsonElement>();
        if (declared.Docker is { } docker) entries[DockerProvider.Id] = Element(Docker(docker));
        if (declared.Kubernetes is { } kubernetes) entries[KubernetesProvider.Id] = Element(Kubernetes(kubernetes));

        if (declared.Manual is { } manual) entries[ManualProvider.Id] = Element(Manual(manual));
        return entries;
    }

    public static IReadOnlyList<SecretNotSet> SecretsNotSet(DeclaredWorkloadProviders declared)
    {
        var fields = new List<SecretNotSet>();
        if (declared.Kubernetes is { ConnectionMode: DeclaredKubernetesConnectionMode.RemoteKubeconfig } kubernetes && string.IsNullOrEmpty(kubernetes.Kubeconfig))
        {
            fields.Add(new SecretNotSet(KubernetesProvider.Id.ToString(), "kubeconfig"));
        }

        foreach (var credential in declared.Docker?.RegistryCredentials ?? [])
        {
            if (string.IsNullOrEmpty(credential.Token))
            {
                fields.Add(new SecretNotSet(DockerProvider.Id.ToString(), $"registry token for '{credential.HostPattern}'"));
            }
        }

        return fields;
    }

    public static WorkloadOrchestratorConfig Selection(DeclaredWorkloadOrchestrator declared) => new()
    {
        Provider = declared.Provider is { } provider && WorkloadProviderId.TryParse(provider.Trim(), out var id) ? id : null,
        AllowUnpinnedImages = declared.AllowUnpinnedImages ?? WorkloadSettingsDefaults.AllowUnpinnedImages,
        Mirrors = [.. (declared.Mirrors ?? []).Select(mirror => new RegistryMirror
        {
            MatchRegistry = mirror.MatchRegistry ?? string.Empty,
            MirrorRegistry = mirror.MirrorRegistry ?? string.Empty,
        })],
    };

    private static JsonObject Docker(DeclaredDockerProvider docker)
    {
        var entry = new JsonObject();
        Set(entry, "socketUri", docker.SocketUri);
        Set(entry, "networkName", docker.NetworkName);
        Set(entry, "gatewayUrl", docker.GatewayUrl);
        if (docker.RegistryCredentials is { } credentials)
        {
            entry["registryCredentials"] = new JsonArray([.. credentials.Select(credential => (JsonNode)new JsonObject
            {
                ["hostPattern"] = credential.HostPattern ?? string.Empty,
                ["username"] = credential.Username ?? string.Empty,
                ["token"] = credential.Token ?? string.Empty,
                ["authType"] = credential.AuthType == DeclaredRegistryAuthType.Bearer ? "bearer" : "basic",
            })]);
        }

        return entry;
    }

    private static JsonObject Kubernetes(DeclaredKubernetesProvider kubernetes)
    {
        var entry = new JsonObject();
        Set(entry, "namespace", kubernetes.Namespace);
        if (kubernetes.ConnectionMode is { } mode)
        {
            entry["connectionMode"] = mode == DeclaredKubernetesConnectionMode.RemoteKubeconfig ? "remoteKubeconfig" : "inCluster";
        }

        Set(entry, "kubeconfig", kubernetes.Kubeconfig);
        Set(entry, "kubeconfigContext", kubernetes.KubeconfigContext);
        Set(entry, "defaultStorageClassName", kubernetes.DefaultStorageClassName);
        Set(entry, "imagePullSecretName", kubernetes.ImagePullSecretName);
        if (kubernetes.AllowUnsupportedOverrides is { } overrides) entry["allowUnsupportedOverrides"] = overrides;
        Set(entry, "gatewayUrl", kubernetes.GatewayUrl);
        return entry;
    }

    private static JsonObject Manual(DeclaredManualProvider manual)
    {
        var entry = new JsonObject();
        Set(entry, "externalGatewayUrl", manual.ExternalGatewayUrl);
        return entry;
    }

    private static void Set(JsonObject entry, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) entry[name] = value;
    }

    private static JsonElement Element(JsonObject entry) => JsonSerializer.SerializeToElement(entry);
}
