namespace Reeve.Infrastructure.Workloads;

public sealed record WorkloadDefaultedPortsReport
{
    public required IReadOnlyList<Type> Defaulted { get; init; }

    public required IReadOnlyList<Type> OnLibraryDefaults { get; init; }
}
