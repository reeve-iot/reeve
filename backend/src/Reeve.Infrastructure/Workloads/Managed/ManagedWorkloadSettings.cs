namespace Reeve.Infrastructure.Workloads.Managed;

public interface IManagedWorkloadSettings
{
    bool ProvidersManaged { get; }

    bool OrchestratorManaged { get; }
}

public sealed record ManagedWorkloadSettings(bool ProvidersManaged, bool OrchestratorManaged) : IManagedWorkloadSettings;
