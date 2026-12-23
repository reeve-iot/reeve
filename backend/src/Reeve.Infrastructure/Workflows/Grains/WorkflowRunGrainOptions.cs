namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowRunGrainOptions
{
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ReminderPeriod { get; set; } = TimeSpan.FromMinutes(1);

    public TimeSpan LeafStopGrace { get; set; } = TimeSpan.FromSeconds(20);
}
