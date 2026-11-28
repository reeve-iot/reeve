using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.Infrastructure.Workloads;

public static class ShippedWorkloadProviders
{
    public static WorkloadProviderDescriptor Describe(WorkloadProviderId provider)
    {
        if (provider == KubernetesProvider.Id)
        {
            return KubernetesProvider.Descriptor;
        }

        if (provider == DockerProvider.Id)
        {
            return DockerProvider.Descriptor;
        }

        return provider == ManualProvider.Id ? ManualProvider.Descriptor : new WorkloadProviderDescriptor { Id = provider };
    }
}
