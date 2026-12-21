namespace Reeve.Infrastructure.BackendCluster;

public enum BackendSiloState
{
    Starting,
    Up,
    Restarting,
    SafeMode,
}

public sealed record BackendSiloStatus(BackendSiloState State, string? Detail);
