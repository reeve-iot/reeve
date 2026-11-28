using Reeve.Application.Devices.ModelFindings;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class NoOpDeviceModelFindingDeltaNotifier : IDeviceModelFindingDeltaNotifier
{
    public Task NotifyDeviceModelFindingsChangedAsync(DeviceModelFindingsChangedEvent payload, CancellationToken cancellationToken) => Task.CompletedTask;
}
