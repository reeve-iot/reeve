namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record DeclaredWorkloadProviders
{
    public DeclaredDockerProvider? Docker { get; init; }

    public DeclaredKubernetesProvider? Kubernetes { get; init; }

    public DeclaredManualProvider? Manual { get; init; }
}

public sealed record DeclaredDockerProvider
{
    public string? SocketUri { get; init; }

    public string? NetworkName { get; init; }

    public string? GatewayUrl { get; init; }

    public List<DeclaredRegistryCredential>? RegistryCredentials { get; init; }
}

public sealed record DeclaredRegistryCredential
{
    public string? HostPattern { get; init; }

    public string? Username { get; init; }

    public string? Token { get; init; }

    public DeclaredRegistryAuthType? AuthType { get; init; }
}

public enum DeclaredRegistryAuthType
{
    Basic,
    Bearer,
}

public sealed record DeclaredKubernetesProvider
{
    public string? Namespace { get; init; }

    public DeclaredKubernetesConnectionMode? ConnectionMode { get; init; }

    public string? Kubeconfig { get; init; }

    public string? KubeconfigContext { get; init; }

    public string? DefaultStorageClassName { get; init; }

    public string? ImagePullSecretName { get; init; }

    public bool? AllowUnsupportedOverrides { get; init; }

    public string? GatewayUrl { get; init; }
}

public enum DeclaredKubernetesConnectionMode
{
    InCluster,
    RemoteKubeconfig,
}

public sealed record DeclaredManualProvider
{
    public string? ExternalGatewayUrl { get; init; }
}

public sealed record DeclaredWorkloadOrchestrator
{
    public string? Provider { get; init; }

    public bool? AllowUnpinnedImages { get; init; }

    public List<DeclaredRegistryMirror>? Mirrors { get; init; }
}

public sealed record DeclaredRegistryMirror
{
    public string? MatchRegistry { get; init; }

    public string? MirrorRegistry { get; init; }
}
