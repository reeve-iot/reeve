using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Workloads;

public static class NotOfferedWorkloadSurface
{
    public const string NotOfferedCode = "reserved_parameter_not_offered";

    public static readonly IReadOnlySet<string> NotOffered = new HashSet<string>(StringComparer.Ordinal)
    {
        WorkloadParameterResolver.ReplicasParameterName,
    };

    public static readonly IReadOnlySet<string> NotOfferedFeatures = new HashSet<string>(StringComparer.Ordinal)
    {
        WorkloadFeatures.Wire(WorkloadFeature.Replicas),
    };

    public static IReadOnlyList<WorkloadReservedParameterDescriptor> ProjectReservedParameters(
        WorkloadManifest workload,
        WorkloadProviderDescriptor? provider)
        => [.. ReservedParameterDescriptorProjector.Project(workload, provider).Where(d => !NotOffered.Contains(d.Name))];

    public static IReadOnlyList<WorkloadProviderInfo> WithoutNotOfferedFeatures(IReadOnlyList<WorkloadProviderInfo> providers)
        => [.. providers.Select(info => info with
        {
            Features = info.Features
                .Where(feature => !NotOfferedFeatures.Contains(feature.Key))
                .ToDictionary(feature => feature.Key, feature => feature.Value, StringComparer.Ordinal),
        })];

    public static string? RefusalFor(IReadOnlyDictionary<string, string?>? values)
    {
        if (values is null)
        {
            return null;
        }

        var name = NotOffered.FirstOrDefault(n => values.TryGetValue(n, out var value) && !string.IsNullOrWhiteSpace(value));
        return name is null ? null : NotOfferedMessage(name);
    }

    public static string? RefusalFor(DeploymentManifest? deployment)
    {
        var name = deployment?.Workloads
            .SelectMany(w => w.Parameters)
            .Select(p => p.Name)
            .FirstOrDefault(NotOffered.Contains);
        return name is null ? null : $"The manifest declares the parameter '{name}'. {Explanation(name)}";
    }

    private static string NotOfferedMessage(string name)
        => $"The parameter '{name}' cannot be set. {Explanation(name)}";

    private static string Explanation(string name)
        => $"Reeve runs every workload as one replica and does not offer '{name}'; remove it and try again.";
}
