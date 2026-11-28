using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Providers.Docker;

namespace Reeve.Infrastructure.Workloads.HostSettings;

public static class WorkloadHostFactsFactory
{
    public static WorkloadSettingsHostFacts For(bool clustered) => new()
    {
        UnavailableTargets = clustered
            ? new Dictionary<WorkloadProviderId, string>
            {
                [DockerProvider.Id] = "the Docker workload provider runs on a single backend instance, and this backend is clustered. "
                    + "Choose Kubernetes or Manual, or leave the provider on Automatic.",
            }
            : new Dictionary<WorkloadProviderId, string>(),
    };
}
