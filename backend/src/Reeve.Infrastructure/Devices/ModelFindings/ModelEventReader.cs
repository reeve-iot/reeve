using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Devices.ModelFindings;

internal static class ModelEventReader
{
    public static async Task<ModelEventFacts> ReadAsync(ReeveDbContext db, Guid deviceId, Guid? modelEventId, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (modelEventId is not { } eventId) return ModelEventFacts.None;
        var since = await db.DeviceModelEvents.AsNoTracking()
            .Where(item => item.DeviceId == deviceId
                && db.DeviceModelEvents.Any(named => named.Id == eventId && item.CreatedAtUtc >= named.CreatedAtUtc))
            .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Id)
            .Select(item => new { item.Id, item.Deltas })
            .ToListAsync(cancellationToken);
        if (since.SingleOrDefault(item => item.Id == eventId) is not { } own) return ModelEventFacts.None;
        var later = since.Where(item => item.Id != eventId)
            .Select(item => ChannelRenumberMapReader.Read(item.Deltas, item.Id, logger));
        return new ModelEventFacts(Followed(ChannelRenumberMapReader.Read(own.Deltas, eventId, logger), later),
            ChannelRenumberMapReader.ButtonListDropped(own.Deltas, eventId, logger), ChannelRenumberMapReader.ReadLabels(own.Deltas));
    }

    internal static IReadOnlyDictionary<ChannelRenumberKey, int?> Followed(IReadOnlyDictionary<ChannelRenumberKey, int?> first,
        IEnumerable<IReadOnlyDictionary<ChannelRenumberKey, int?>> later) =>
        later.Aggregate(first, (moved, next) => moved.ToDictionary(item => item.Key, item => Moved(item.Key.CapabilityKey, item.Value, next)));

    private static int? Moved(string capabilityKey, int? number, IReadOnlyDictionary<ChannelRenumberKey, int?> next) =>
        number is { } held && next.TryGetValue(new ChannelRenumberKey(capabilityKey, held), out var moved) ? moved : number;
}
