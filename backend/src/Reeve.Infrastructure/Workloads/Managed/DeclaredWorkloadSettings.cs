namespace Reeve.Infrastructure.Workloads.Managed;

public sealed record DeclaredWorkloadProviders
{
    public DeclaredDockerProvider? Docker { get; set; }

    public DeclaredKubernetesProvider? Kubernetes { get; set; }

    public DeclaredManualProvider? Manual { get; set; }
}

public sealed record DeclaredDockerProvider
{
    public string? SocketUri { get; set; }

    public string? NetworkName { get; set; }

    public string? GatewayUrl { get; set; }

    public List<DeclaredRegistryCredential>? RegistryCredentials { get; set; }
}

public sealed record DeclaredRegistryCredential
{
    public string? HostPattern { get; set; }

    public string? Username { get; set; }

    public string? Token { get; set; }

    public DeclaredRegistryAuthType? AuthType { get; set; }
}

public enum DeclaredRegistryAuthType
{
    Basic,
    Bearer,
}

public sealed record DeclaredKubernetesProvider
{
    public string? Namespace { get; set; }

    public DeclaredKubernetesConnectionMode? ConnectionMode { get; set; }

    public string? Kubeconfig { get; set; }

    public string? KubeconfigContext { get; set; }

    public string? DefaultStorageClassName { get; set; }

    public string? ImagePullSecretName { get; set; }

    public bool? AllowUnsupportedOverrides { get; set; }

    public string? GatewayUrl { get; set; }
}

public enum DeclaredKubernetesConnectionMode
{
    InCluster,
    RemoteKubeconfig,
}

public sealed record DeclaredManualProvider
{
    public string? ExternalGatewayUrl { get; set; }
}

public sealed record DeclaredWorkloadOrchestrator
{
    public string? Provider { get; set; }

    public bool? AllowUnpinnedImages { get; set; }

    public List<DeclaredRegistryMirror>? Mirrors { get; set; }
}

public sealed record DeclaredRegistryMirror
{
    public string? MatchRegistry { get; set; }

    public string? MirrorRegistry { get; set; }
}
