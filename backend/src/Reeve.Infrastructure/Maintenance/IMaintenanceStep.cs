namespace Reeve.Infrastructure.Maintenance;

public interface IMaintenanceStep
{
    Task<StepOutcome> RunAsync(CancellationToken stop);
}
