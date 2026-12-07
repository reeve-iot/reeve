using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Workloads;

public sealed class NoWorkloadProviderRegistry : IWorkloadProviderRegistry
{
    public IReadOnlyCollection<WorkloadProviderId> RegisteredProviders => [];

    public IReadOnlyCollection<WorkloadProviderDescriptor> Descriptors => [];

    public IWorkloadProvider? TryResolve(WorkloadProviderId provider) => null;

    public IWorkloadProvider Resolve(WorkloadProviderId provider) => throw new WorkloadProviderNotRegisteredException(provider);

    public WorkloadProviderDescriptor Describe(WorkloadProviderId provider) => ShippedWorkloadProviders.Describe(provider);
}
