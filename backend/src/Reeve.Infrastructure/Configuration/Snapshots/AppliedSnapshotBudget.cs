namespace Reeve.Infrastructure.Configuration.Snapshots;

public sealed record AppliedSnapshotBudget(TimeSpan Resolution)
{
    public static AppliedSnapshotBudget Default { get; } = new(TimeSpan.FromSeconds(7));
}

internal sealed record AppliedSnapshotPassBudget(TimeSpan Resolution)
{
    public static AppliedSnapshotPassBudget Default { get; } = new(AppliedSnapshotExecutor.Interval);
}
