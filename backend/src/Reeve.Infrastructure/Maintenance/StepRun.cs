using Orleans;

namespace Reeve.Infrastructure.Maintenance;

[GenerateSerializer, Immutable, Alias("reeve.maintenance.StepRun")]
public abstract record StepRun
{
    private StepRun()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.maintenance.StepRun.Completed")]
    public sealed record Completed([property: Id(0)] string? Detail) : StepRun;

    [GenerateSerializer, Immutable, Alias("reeve.maintenance.StepRun.Failed")]
    public sealed record Failed([property: Id(0)] string Error) : StepRun;

    [GenerateSerializer, Immutable, Alias("reeve.maintenance.StepRun.UnknownStep")]
    public sealed record UnknownStep : StepRun;
}
