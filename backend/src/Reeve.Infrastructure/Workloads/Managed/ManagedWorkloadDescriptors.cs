using Microsoft.Extensions.Configuration;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Workloads.Managed;

public static class WorkloadProvidersDescriptor
{
    public const string SectionName = "WorkloadProviders";

    private static readonly string[] ProviderKeys = [nameof(DeclaredWorkloadProviders.Docker), nameof(DeclaredWorkloadProviders.Kubernetes), nameof(DeclaredWorkloadProviders.Manual)];

    internal static DeclaredWorkloadProviders? Bind(IConfiguration configuration) => configuration.Get<DeclaredWorkloadProviders>();

    public static IReadOnlyList<string> SecretFields { get; } = ["Docker:RegistryCredentials:*:Token", "Kubernetes:Kubeconfig"];

    public static IReadOnlyList<string> Validate(DeclaredWorkloadProviders declared, IConfigurationSection section)
    {
        var problems = new List<string>();
        var bound = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(DeclaredWorkloadProviders.Docker)] = declared.Docker is not null,
            [nameof(DeclaredWorkloadProviders.Kubernetes)] = declared.Kubernetes is not null,
            [nameof(DeclaredWorkloadProviders.Manual)] = declared.Manual is not null,
        };
        AddUndeclaredProviderProblems(problems, bound, section);

        if (bound.Values.All(isBound => !isBound) && problems.Count == 0)
            problems.Add("no provider is declared");
        if (declared.Docker?.RegistryCredentials is { } credentials)
            AddCredentialProblems(problems, credentials);

        return problems;
    }

    private static void AddUndeclaredProviderProblems(List<string> problems, Dictionary<string, bool> bound, IConfigurationSection section)
    {
        foreach (var child in section.GetChildren())
        {
            if (ProviderKeys.Contains(child.Key, StringComparer.OrdinalIgnoreCase) && !bound[child.Key])
                problems.Add($"{child.Key} declares no setting, so it cannot count as declared; give it a setting such as {ExampleSetting(child.Key)}");
        }
    }

    private static void AddCredentialProblems(List<string> problems, IReadOnlyList<DeclaredRegistryCredential> credentials)
    {
        for (var index = 0; index < credentials.Count; index++)
        {
            var credential = credentials[index];
            if (string.IsNullOrWhiteSpace(credential.HostPattern)) problems.Add($"Docker:RegistryCredentials:{index}:HostPattern must not be empty");
            if (string.IsNullOrWhiteSpace(credential.Username)) problems.Add($"Docker:RegistryCredentials:{index}:Username must not be empty");
            if (string.IsNullOrWhiteSpace(credential.Token)) problems.Add($"Docker:RegistryCredentials:{index}:Token must be set");
        }
    }

    private static string ExampleSetting(string provider) =>
        provider.Equals(nameof(DeclaredWorkloadProviders.Manual), StringComparison.OrdinalIgnoreCase) ? "ExternalGatewayUrl (an empty value declares it without an address)"
        : provider.Equals(nameof(DeclaredWorkloadProviders.Docker), StringComparison.OrdinalIgnoreCase) ? "SocketUri (an empty value declares it with the defaults)"
        : "ConnectionMode (InCluster declares it with the defaults)";
}

public static class WorkloadOrchestratorDescriptor
{
    public const string SectionName = "WorkloadOrchestrator";

    private static readonly string[] CompiledInProviders = [DockerProvider.Id.Value, KubernetesProvider.Id.Value, ManualProvider.Id.Value];

    internal static DeclaredWorkloadOrchestrator? Bind(IConfiguration configuration) => configuration.Get<DeclaredWorkloadOrchestrator>();

    public static IReadOnlyList<string> Validate(DeclaredWorkloadOrchestrator declared)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(declared.Provider))
            problems.Add($"Provider is required; name one of {string.Join(", ", CompiledInProviders)}");
        else if (!CompiledInProviders.Contains(declared.Provider.Trim(), StringComparer.OrdinalIgnoreCase))
            problems.Add($"Provider '{declared.Provider}' is not a provider of this build; name one of {string.Join(", ", CompiledInProviders)}");
        if (declared.AllowUnpinnedImages is not null)
            problems.Add("AllowUnpinnedImages was removed in 1.5.0 and has no effect; delete the key");
        var mirrors = declared.Mirrors ?? [];
        for (var index = 0; index < mirrors.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(mirrors[index].MatchRegistry)) problems.Add($"Mirrors:{index}:MatchRegistry must not be empty");
            if (string.IsNullOrWhiteSpace(mirrors[index].MirrorRegistry)) problems.Add($"Mirrors:{index}:MirrorRegistry must not be empty");
        }

        return problems;
    }
}
