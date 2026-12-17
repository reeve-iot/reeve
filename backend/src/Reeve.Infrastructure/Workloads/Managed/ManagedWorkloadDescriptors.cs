using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Workloads.HostSettings;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Workloads.Managed;

public sealed class WorkloadProvidersDescriptor(IConfiguration configuration) : IAppliedSnapshotDescriptor<DeclaredWorkloadProviders>
{
    public const string SectionName = "WorkloadProviders";

    private static readonly string[] ProviderKeys = [nameof(DeclaredWorkloadProviders.Docker), nameof(DeclaredWorkloadProviders.Kubernetes), nameof(DeclaredWorkloadProviders.Manual)];

    public string Feature => FeatureKeys.WorkloadProviders;

    public string Section => SectionName;

    internal static DeclaredWorkloadProviders? Bind(IConfiguration configuration) => configuration.Get<DeclaredWorkloadProviders>();

    public int SchemaVersion => 1;

    public IReadOnlyList<string> SecretFields { get; } = ["Docker:RegistryCredentials:*:Token", "Kubernetes:Kubeconfig"];

    public string DataProtectionPurpose => WorkloadSecretProtection.Purpose;

    public IReadOnlyList<string> Validate(DeclaredWorkloadProviders declared)
    {
        var problems = new List<string>();
        var bound = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(DeclaredWorkloadProviders.Docker)] = declared.Docker is not null,
            [nameof(DeclaredWorkloadProviders.Kubernetes)] = declared.Kubernetes is not null,
            [nameof(DeclaredWorkloadProviders.Manual)] = declared.Manual is not null,
        };
        AddUndeclaredProviderProblems(problems, bound);

        if (bound.Values.All(isBound => !isBound) && problems.Count == 0)
            problems.Add("no provider is declared");
        if (declared.Docker?.RegistryCredentials is { } credentials)
            AddCredentialProblems(problems, credentials);

        return problems;
    }

    private void AddUndeclaredProviderProblems(List<string> problems, Dictionary<string, bool> bound)
    {
        foreach (var child in configuration.GetSection(ManagedSections.PathOf(SectionName)).GetChildren())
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

public sealed class WorkloadOrchestratorDescriptor : IAppliedSnapshotDescriptor<DeclaredWorkloadOrchestrator>
{
    public const string SectionName = "WorkloadOrchestrator";

    private static readonly string[] CompiledInProviders = [DockerProvider.Id.Value, KubernetesProvider.Id.Value, ManualProvider.Id.Value];

    public string Feature => FeatureKeys.WorkloadOrchestrator;

    public string Section => SectionName;

    internal static DeclaredWorkloadOrchestrator? Bind(IConfiguration configuration) => configuration.Get<DeclaredWorkloadOrchestrator>();

    public int SchemaVersion => 1;

    public IReadOnlyList<string> SecretFields { get; } = [];

    public string DataProtectionPurpose => WorkloadSecretProtection.Purpose;

    public IReadOnlyList<string> Validate(DeclaredWorkloadOrchestrator declared)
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
