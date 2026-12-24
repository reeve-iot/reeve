using Reeve.Domain.Entities;
using Reeve.Infrastructure.Maintenance;

namespace Reeve.Infrastructure.Devices.ModelChanges;

public sealed class DeviceRedescribeStep(DeviceModelJobRunner runner) : IMaintenanceStep
{
    public const string Name = "device-redescribe";

    private static readonly string[] Kinds = [DeviceModelJobKinds.Redescribe];

    public async Task<StepOutcome> RunAsync(CancellationToken stop)
    {
        await runner.DrainAsync(Kinds, stop).ConfigureAwait(false);
        return new StepOutcome.Done();
    }
}
