using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Integrations;

internal sealed class RemovedPluginInstanceExposure(ISystemClock clock) : IFollow<PluginInstanceRemoved>
{
    public async Task HandleAsync(PluginInstanceRemoved happened, IEventContext context, CancellationToken ct)
    {
        await DeviceModelLock.TakeAsync(context.Database, ct);
        await SqlDeviceExposureMetadataStore.ReleasePluginInstanceAsync(
            context.Database, happened.InstanceId, clock.UtcNow, ct);
    }
}
