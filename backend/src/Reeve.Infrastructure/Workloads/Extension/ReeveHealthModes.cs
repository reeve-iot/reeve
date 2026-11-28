using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Workloads.Extension;

public static class ReeveHealthModes
{
    public static readonly WorkloadHealthMode AdapterSession = new("adapter-session");
}
