using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceModelJobsStep(DeviceModelJobRunner runner) : IMaintenanceStep
{
    public const string Name = "device-model-jobs";

    private static readonly string[] Kinds = [DeviceModelJobKinds.Revalidate, DeviceModelJobKinds.Settle, DeviceModelJobKinds.Collapse];

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        await runner.DrainAsync(Kinds, stop).ConfigureAwait(false);
        return new StepOutcome.Done();
    }
}
