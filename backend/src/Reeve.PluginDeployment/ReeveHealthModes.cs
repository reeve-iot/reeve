using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.PluginDeployment;

public static class ReeveHealthModes
{
    public static readonly WorkloadHealthMode AdapterSession = new("adapter-session");
}
