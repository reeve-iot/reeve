using System.Text.Json;
using Orleans;
using Reeve.Infrastructure.Persistence.SeedData.DemoContent;

namespace Reeve.Infrastructure.Plugins.DemoContent;

[GenerateSerializer, Alias("reeve.demoContent.DemoContentRunState")]
internal enum DemoContentRunState
{
    Queued,

    Running,

    Succeeded,

    Failed,
}

[GenerateSerializer, Immutable, Alias("reeve.demoContent.DemoContentRun")]
internal sealed record DemoContentRun(
    [property: Id(0)] Guid RunId,
    [property: Id(1)] DemoContentRunState State,
    [property: Id(2)] DateTimeOffset StartedAt,
    [property: Id(3)] DateTimeOffset? EndedAt = null,
    [property: Id(4)] string? Outcome = null,
    [property: Id(5)] string? Detail = null,
    [property: Id(6)] int DeviceCount = 0)
{
    public bool IsActive => State is DemoContentRunState.Queued or DemoContentRunState.Running;

    public static DemoContentRun Start(DateTimeOffset now) => new(Guid.NewGuid(), DemoContentRunState.Queued, now);

    public DemoContentRun Ended(DemoSeedResult result, DateTimeOffset now) => this with
    {
        State = result.Outcome == DemoSeedOutcome.Seeded ? DemoContentRunState.Succeeded : DemoContentRunState.Failed,
        EndedAt = now,
        Outcome = JsonNamingPolicy.CamelCase.ConvertName(result.Outcome.ToString()),
        Detail = result.Describe(),
        DeviceCount = result.DeviceCount,
    };

    public DemoContentRun Broken(string reason, DateTimeOffset now) =>
        Failed("error", $"The demo-content run failed: {reason}", now);

    public DemoContentRun Interrupted(DateTimeOffset now) =>
        Failed("interrupted", "The run was interrupted by a restart. Start it again.", now);

    private DemoContentRun Failed(string outcome, string detail, DateTimeOffset now) => this with
    {
        State = DemoContentRunState.Failed,
        EndedAt = now,
        Outcome = outcome,
        Detail = detail,
    };
}

[GenerateSerializer, Alias("reeve.demoContent.DemoContentState")]
internal sealed class DemoContentState
{
    [Id(0)]
    public DemoContentRun? Latest { get; set; }
}
