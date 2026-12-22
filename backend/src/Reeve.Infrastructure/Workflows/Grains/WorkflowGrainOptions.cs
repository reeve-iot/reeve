namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed class WorkflowGrainOptions
{
    public TimeSpan BackstopPeriod { get; set; } = TimeSpan.FromMinutes(1);
}
