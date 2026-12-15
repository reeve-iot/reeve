using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Core.Network;
using Reeve.Workloads.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Workloads;

public static class NotOfferedWorkloadSurface
{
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
}
