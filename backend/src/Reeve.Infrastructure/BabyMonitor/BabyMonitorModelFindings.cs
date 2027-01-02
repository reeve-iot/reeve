using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.BabyMonitor;

internal sealed class BabyMonitorModelFindings(IBusinessEvents events, ISystemClock clock, ILogger<BabyMonitorModelFindings> logger)
    : IFollow<DeviceModelChanged>
{
    public async Task HandleAsync(DeviceModelChanged happened, IEventContext context, CancellationToken ct) =>
        await new ModelChangeFindings(context.Database, events, logger)
            .SettleAsync([new BabyMonitorProfileReferenceSource(context.Database)], happened, clock.UtcNow, ct);
}
