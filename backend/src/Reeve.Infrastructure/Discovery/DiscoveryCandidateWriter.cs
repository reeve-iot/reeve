using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.ObjectStorage;
using CandidateDto = Reeve.PluginAbstractions.Discovery.DiscoveredCandidate;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.Discovery;

public sealed partial class DiscoveryCandidateWriter(
    ReeveDbContext db,
    [FromKeyedServices("core:discovery")] IObjectStorage storage,
    PluginRegistry pluginRegistry,
    IAuditWriter auditWriter,
    IOptions<DiscoveryOptions> options,
    DomainMetrics metrics,
    ISystemClock clock,
    ILogger<DiscoveryCandidateWriter> logger)
{
    public async Task<int> WriteAsync(IEnumerable<CandidateDto> candidates, CancellationToken cancellationToken)
    {
        var devices = new Dictionary<(string Type, string Identifier), CandidateDto>();
        foreach (var candidate in candidates)
        {
            devices[(candidate.Type, candidate.Identifier)] = candidate;
        }

        if (devices.Count == 0)
        {
            return 0;
        }

        var known = await ReadKnownAsync(devices.Keys, cancellationToken).ConfigureAwait(false);
        var matcherIndex = pluginRegistry.MatcherIndex;
        var failures = new List<Exception>();
        foreach (var (key, candidate) in devices)
        {
            var matched = candidate with { SuggestedPluginTypeId = matcherIndex.Match(candidate) ?? candidate.SuggestedPluginTypeId };
            try
            {
                if (known.TryGetValue(key, out var id))
                {
                    await RefreshAsync(id, matched, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await AddAsync(matched, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
            {
                LogNotSaved(logger, failure, key.Type, key.Identifier);
                failures.Add(failure);
                db.ChangeTracker.Clear();
            }
        }

        if (failures.Count == devices.Count)
        {
            throw new InvalidOperationException(
                $"None of the {devices.Count} discovered device(s) could be saved: {failures[0].Message}", failures[0]);
        }

        return devices.Count;
    }

    private async Task<Dictionary<(string Type, string Identifier), Guid>> ReadKnownAsync(
        IReadOnlyCollection<(string Type, string Identifier)> keys, CancellationToken cancellationToken)
    {
        var types = keys.Select(key => key.Type).Distinct().ToList();
        var identifiers = keys.Select(key => key.Identifier).Distinct().ToList();
        return await db.DiscoveredCandidates
            .AsNoTracking()
            .Where(row => types.Contains(row.Type) && identifiers.Contains(row.Identifier))
            .Select(row => new { row.Type, row.Identifier, row.Id })
            .ToDictionaryAsync(row => (row.Type, row.Identifier), row => row.Id, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task AddAsync(CandidateDto candidate, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        db.DiscoveredCandidates.Add(new CandidateEntity(
            id: Guid.NewGuid(),
            type: candidate.Type,
            identifier: candidate.Identifier,
            suggestedPluginTypeId: candidate.SuggestedPluginTypeId,
            firstSeenUtc: now,
            lastSeenUtc: now,
            expiresAtUtc: ExpiryFrom(now)));
        await storage.PutBytesAsync(
            CandidateEntity.MetadataKey(candidate.Type, candidate.Identifier), MetadataBytes(candidate), options: null, ct: cancellationToken)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        metrics.RecordDiscoveryCandidate(candidate.Type);
        await auditWriter.WriteAsync(new AuditEntry(
            ActorUserId: null,
            "discovery.candidate.detected",
            "discovery",
            Metadata: new
            {
                type = candidate.Type,
                identifier = candidate.Identifier,
                suggestedPluginTypeId = candidate.SuggestedPluginTypeId
            }),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshAsync(Guid id, CandidateDto candidate, CancellationToken cancellationToken)
    {
        var storageKey = CandidateEntity.MetadataKey(candidate.Type, candidate.Identifier);
        var metadata = MetadataBytes(candidate);
        var stored = await storage.GetBytesAsync(storageKey, cancellationToken).ConfigureAwait(false);
        if (stored is null || !stored.AsSpan().SequenceEqual(metadata))
        {
            await storage.PutBytesAsync(storageKey, metadata, options: null, ct: cancellationToken).ConfigureAwait(false);
        }

        var now = clock.UtcNow;
        await db.DiscoveredCandidates
            .Where(row => row.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.LastSeenUtc, now)
                .SetProperty(row => row.ExpiresAtUtc, ExpiryFrom(now))
                .SetProperty(row => row.SuggestedPluginTypeId, candidate.SuggestedPluginTypeId), cancellationToken)
            .ConfigureAwait(false);
    }

    private DateTimeOffset ExpiryFrom(DateTimeOffset now) => now.AddMinutes(options.Value.CandidateTtlMinutes);

    private static byte[] MetadataBytes(CandidateDto candidate) => Encoding.UTF8.GetBytes(SerializeMetadata(candidate.Metadata));

    internal static string SerializeMetadata(IReadOnlyDictionary<string, object?> metadata)
    {
        var safe = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (key is "host" or "port" or "addresses" or "instanceName" or "serviceType"
                or "address" or "st" or "server" or "location"
                or "vendor" or "product" or "serial" or "manufacturer" or "productName" or "devPath"
                or "rssi" or "name" or "manufacturerData" or "serviceUUIDs"
                or "vendorClassIdentifier" or "hostname" or "parameterRequestList" or "messageType"
                or "mac" or "ip" or "connectionType" or "oui")
            {
                safe[key] = value;
            }
        }
        return JsonSerializer.Serialize(safe);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The discovered device ({Type}, {Identifier}) could not be saved.")]
    private static partial void LogNotSaved(ILogger logger, Exception failure, string type, string identifier);
}
