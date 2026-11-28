using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal static class SettleScanEligibility
{
    public static bool IsTriggeringReport(ModelChangePathKind path, ModelChangeOrigin origin) =>
        path == ModelChangePathKind.Unchanged && origin is ModelChangeOrigin.Discovery or ModelChangeOrigin.Rediscover;

    public static IQueryable<DeviceModelFinding> SettleableWarnings(ReeveDbContext db) =>
        db.DeviceModelFindings.Where(finding => finding.ClearedAtUtc == null
            && finding.Severity == FindingSeverity.Warning
            && finding.Code != DeviceModelFindingCodes.ChannelLabelsOrphaned);

    public static bool AnySourceAwaitingDescription(IEnumerable<DeviceSource> sources) =>
        sources.Select(source => DeviceSourceModels.Of(source,
            CapabilityAvailabilityDescriptorDeserializer.DeserializeLenient(source.CurrentState?.CapabilityDescriptorJson)))
            .Any(model => model.AwaitingDescription);

    public static async Task<bool> ShouldSettleAsync(ReeveDbContext db, Guid deviceId, CancellationToken cancellationToken)
    {
        if (!await SettleableWarnings(db).AnyAsync(finding => finding.DeviceId == deviceId, cancellationToken).ConfigureAwait(false))
            return false;
        var device = await db.LogicalDevices.AsNoTracking().Include(item => item.Sources).ThenInclude(source => source.CurrentState)
            .SingleOrDefaultAsync(item => item.Id == deviceId, cancellationToken).ConfigureAwait(false);
        return device is not null && !AnySourceAwaitingDescription(device.Sources);
    }
}
