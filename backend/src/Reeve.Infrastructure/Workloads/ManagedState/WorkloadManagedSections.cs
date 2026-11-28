using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Workloads.ManagedState;

public static class WorkloadManagedSections
{
    public const string Providers = "WorkloadProviders";

    public const string Orchestrator = "WorkloadOrchestrator";

    public static string DeclaredProviderPath { get; } = $"{ManagedSections.PathOf(Orchestrator)}:Provider";
}
