using Microsoft.Extensions.Options;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Workloads.HostBootstrap;

public sealed class GatewayBaseUrlBuilder
{
    public const string PodNamespacePath = "/var/run/secrets/kubernetes.io/serviceaccount/namespace";
    private const int DefaultWsPort = 80;

    private readonly GatewayEndpointOptions options;
    private readonly string? backendNamespace;

    public GatewayBaseUrlBuilder(IOptions<GatewayEndpointOptions> options)
        : this(options, ReadPodNamespace)
    {
    }

    internal GatewayBaseUrlBuilder(IOptions<GatewayEndpointOptions> options, Func<string?> readPodNamespace)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(readPodNamespace);
        this.options = options.Value;
        backendNamespace = this.options.BackendNamespace ?? readPodNamespace();
    }

    public string? BaseUrlFor(WorkloadProviderId provider, GatewaySettingsRow row, bool hostNetwork = false)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (provider == KubernetesProvider.Id)
        {
            return Kubernetes(row);
        }

        if (provider == DockerProvider.Id)
        {
            return FirstNonBlank(row.DockerGatewayUrl, row.ManualExternalGatewayUrl) ?? Docker(hostNetwork);
        }

        return provider == ManualProvider.Id ? FirstNonBlank(row.ManualExternalGatewayUrl) : null;
    }

    private string Docker(bool hostNetwork)
        => hostNetwork && options.BackendPublishedPort is { } published
            ? $"ws://127.0.0.1:{published}"
            : $"ws://{options.BackendServiceName}:{options.BackendPort}";

    private string Kubernetes(GatewaySettingsRow row)
    {
        if (FirstNonBlank(row.KubernetesGatewayUrl) is { } overridden)
        {
            return overridden;
        }

        var ns = FirstNonBlank(backendNamespace, row.KubernetesNamespace) ?? options.DefaultNamespace;
        var port = options.BackendServicePort == DefaultWsPort ? "" : $":{options.BackendServicePort}";
        return $"ws://{options.BackendServiceName}.{ns}.svc.cluster.local{port}";
    }

    private static string? FirstNonBlank(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    private static string? ReadPodNamespace()
    {
        try
        {
            return File.Exists(PodNamespacePath) ? File.ReadAllText(PodNamespacePath).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
