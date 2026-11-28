using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Application.Discovery;
using Reeve.Discovery.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Discovery;

public sealed class HardwareInventoryIngestor
{
    private const string DevicePathPrefix = "/dev/";

    private readonly INodeHardwareInventoryStore _store;
    private readonly Reeve.Application.Abstractions.ISystemClock _clock;

    public HardwareInventoryIngestor(INodeHardwareInventoryStore store, Reeve.Application.Abstractions.ISystemClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public async Task IngestAsync(HardwareInventoryEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (string.IsNullOrWhiteSpace(envelope.NodeName) || string.IsNullOrWhiteSpace(envelope.DevicePath))
        {
            return;
        }

        if (!IsTrustedDevicePath(envelope.DevicePath))
        {
            return;
        }

        var attributesJson = SerializeAttributes(envelope.Attributes);

        var now = _clock.UtcNow;

        var existing = await _store.FindAsync(envelope.NodeName, envelope.DevicePath, ct);
        if (existing is null)
        {
            await _store.AddAsync(
                new NodeHardwareInventoryItem(
                    id: Guid.NewGuid(),
                    nodeName: envelope.NodeName,
                    deviceKind: string.IsNullOrWhiteSpace(envelope.DeviceKind) ? "unknown" : envelope.DeviceKind,
                    devicePath: envelope.DevicePath,
                    label: envelope.Label,
                    attributesJson: attributesJson,
                    firstSeenUtc: now,
                    lastSeenUtc: now),
                ct);

            try
            {
                await _store.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                return;
            }
        }
        else
        {
            existing.UpdateSeen(now, envelope.Label, attributesJson);
            try
            {
                await _store.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException race) when (DatabaseContention.IsLostOptimisticRace(race))
            {
                return;
            }
        }
    }

    private static bool IsTrustedDevicePath(string devicePath) =>
        devicePath.StartsWith(DevicePathPrefix, StringComparison.Ordinal);

    private static bool IsUniqueViolation(DbUpdateException ex)
    {
        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            if (inner is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return true;
            }
        }

        return false;
    }

    private static string? SerializeAttributes(IReadOnlyDictionary<string, object?>? attributes)
    {
        if (attributes is null || attributes.Count == 0)
        {
            return null;
        }

        return JsonSerializer.Serialize(attributes);
    }
}
