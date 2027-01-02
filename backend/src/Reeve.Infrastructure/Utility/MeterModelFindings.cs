using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;

namespace Reeve.Infrastructure.Utility;

internal sealed class MeterModelFindings(IBusinessEvents events, ISystemClock clock, ILogger<MeterModelFindings> logger)
    : IFollow<DeviceModelChanged>
{
    public async Task HandleAsync(DeviceModelChanged happened, IEventContext context, CancellationToken ct) =>
        await new ModelChangeFindings(context.Database, events, logger)
            .SettleAsync([new UtilityMeterReferenceSource(context.Database)], happened, clock.UtcNow, ct);
}
