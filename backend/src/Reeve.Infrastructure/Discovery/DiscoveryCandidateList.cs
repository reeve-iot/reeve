using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Auditing;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Discovery;

internal sealed partial class DiscoveryCandidateList
{
    public static readonly TimeSpan KeptAfterExpiry = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan DismissedKeptAfterExpiry = TimeSpan.FromDays(1);

    private const string StorageKey = "core:discovery";

    private const int DetailReaders = 8;

    private readonly Dictionary<(string Type, string Identifier), Candidate> held = [];
    private readonly IApplicationScopes scopes;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly int limit;
    private readonly TimeSpan timeToLive;
    private readonly TimeSpan quietAfter;
    private List<Candidate> overLimit = [];
    private bool isFull;

    private DiscoveryCandidateList(IApplicationScopes scopes, DiscoveryOptions options, TimeProvider time, ILogger logger)
    {
        this.scopes = scopes;
        this.time = time;
        this.logger = logger;
        limit = options.MaxCandidates;
        timeToLive = TimeSpan.FromMinutes(options.CandidateTtlMinutes);
        quietAfter = 2 * TimeSpan.FromSeconds(options.IntervalSeconds);
    }

    public bool MissesStoredRows { get; private set; }

    public static async Task<DiscoveryCandidateList> ReadAsync(
        IApplicationScopes scopes, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        var list = new DiscoveryCandidateList(
            scopes, scope.ServiceProvider.GetRequiredService<IOptions<DiscoveryOptions>>().Value, time, logger);
        await list.ReadStoredAsync(scope.ServiceProvider, cancellationToken);
        return list;
    }

    public HeldCandidate[] Current()
    {
        var now = time.GetUtcNow();
        return [.. held.Values
            .Where(candidate => candidate.ExpiresAt > now)
            .OrderByDescending(candidate => candidate.LastSeen)
            .Select(candidate => candidate.Shown())];
    }

    public async Task<SightingsOutcome> SeenAsync(IReadOnlyCollection<DeviceSighting> sightings)
    {
        var now = time.GetUtcNow();
        var failures = new List<Exception>();
        var unknown = new List<DeviceSighting>();
        foreach (var sighting in sightings)
        {
            if (held.TryGetValue((sighting.Type, sighting.Identifier), out var candidate))
            {
                await KeepFailureAsync(RefreshAsync(candidate, sighting, now), sighting, failures);
            }
            else
            {
                unknown.Add(sighting);
            }
        }

        overLimit = await RemoveAsync(overLimit);
        await RemoveAsync([.. held.Values.Where(candidate => candidate.KeptUntil <= now)]);
        await MakeRoomAsync(unknown.Count, now);
        var room = Math.Max(0, limit - held.Count);
        ReportRefused(unknown.Count - room);
        foreach (var sighting in unknown.Take(room))
        {
            await KeepFailureAsync(AddAsync(sighting, now), sighting, failures);
        }

        return new SightingsOutcome(failures.Count, failures.FirstOrDefault()?.Message);
    }

    public async Task<HeldCandidate?> DismissAsync(Guid id)
    {
        var candidate = held.Values.FirstOrDefault(candidate => candidate.Id == id);
        if (candidate is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        await using var scope = scopes.Open();
        var stored = await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DiscoveredCandidates
            .Where(row => row.Id == id)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DismissedAtUtc, now));
        if (stored == 0)
        {
            held.Remove((candidate.Type, candidate.Identifier));
            return null;
        }

        candidate.DismissedAt = now;
        return candidate.Shown();
    }

    private async Task ReadStoredAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var rows = await services.GetRequiredService<ReeveDbContext>().DiscoveredCandidates
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var expiresAt = time.GetUtcNow() + timeToLive;
        var stored = LeastMissedFirst(rows.Select(row => new Candidate(row.Id, row.Type, row.Identifier, row.FirstSeenUtc)
        {
            SuggestedPluginTypeId = row.SuggestedPluginTypeId,
            LastSeen = row.LastSeenUtc,
            ExpiresAt = expiresAt,
            DismissedAt = row.DismissedAtUtc,
        })).ToList();
        overLimit = [.. stored.Take(stored.Count - limit)];
        foreach (var candidate in stored.Skip(overLimit.Count))
        {
            held.Add((candidate.Type, candidate.Identifier), candidate);
        }

        var unread = new Queue<Candidate>(held.Values);
        await Task.WhenAll(Enumerable.Range(0, DetailReaders).Select(_ => ReadDetailsAsync(unread, cancellationToken)));
    }

    private async Task ReadDetailsAsync(Queue<Candidate> unread, CancellationToken cancellationToken)
    {
        await using var scope = scopes.Open();
        var storage = scope.ServiceProvider.GetRequiredKeyedService<IObjectStorage>(StorageKey);
        while (unread.TryDequeue(out var candidate))
        {
            var stored = await storage.GetBytesAsync(
                DiscoveredCandidate.MetadataKey(candidate.Type, candidate.Identifier), cancellationToken);
            if (stored is not null && Encoding.UTF8.GetString(stored) is var metadata && DiscoveryMetadata.IsReadable(metadata))
            {
                candidate.Metadata = metadata;
                candidate.StoredMetadata = DiscoveryMetadata.OfTheDevice(metadata);
            }
        }
    }

    private async Task RefreshAsync(Candidate candidate, DeviceSighting sighting, DateTimeOffset now)
    {
        candidate.LastSeen = now;
        candidate.ExpiresAt = now + timeToLive;
        var metadata = DiscoveryMetadata.OfTheDevice(sighting.MetadataJson);
        if (candidate.StoredMetadata != metadata)
        {
            await using var scope = scopes.Open();
            await StoreMetadataAsync(scope.ServiceProvider, sighting);
            candidate.StoredMetadata = metadata;
        }

        candidate.Metadata = sighting.MetadataJson;
        if (candidate.SuggestedPluginTypeId != sighting.SuggestedPluginTypeId)
        {
            await using var scope = scopes.Open();
            await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DiscoveredCandidates
                .Where(row => row.Id == candidate.Id)
                .ExecuteUpdateAsync(row => row
                    .SetProperty(entity => entity.LastSeenUtc, now)
                    .SetProperty(entity => entity.ExpiresAtUtc, candidate.ExpiresAt)
                    .SetProperty(entity => entity.SuggestedPluginTypeId, sighting.SuggestedPluginTypeId));
            candidate.SuggestedPluginTypeId = sighting.SuggestedPluginTypeId;
        }
    }

    private async Task AddAsync(DeviceSighting sighting, DateTimeOffset now)
    {
        var candidate = new Candidate(Guid.NewGuid(), sighting.Type, sighting.Identifier, now)
        {
            SuggestedPluginTypeId = sighting.SuggestedPluginTypeId,
            Metadata = sighting.MetadataJson,
            StoredMetadata = DiscoveryMetadata.OfTheDevice(sighting.MetadataJson),
            LastSeen = now,
            ExpiresAt = now + timeToLive,
        };
        await using var scope = scopes.Open();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.DiscoveredCandidates.Add(new DiscoveredCandidate(
            candidate.Id, candidate.Type, candidate.Identifier, candidate.SuggestedPluginTypeId,
            candidate.FirstSeen, candidate.LastSeen, candidate.ExpiresAt));
        await StoreMetadataAsync(scope.ServiceProvider, sighting);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            MissesStoredRows = true;
            throw;
        }

        held.Add((candidate.Type, candidate.Identifier), candidate);
        scope.ServiceProvider.GetRequiredService<DomainMetrics>().RecordDiscoveryCandidate(candidate.Type);
        await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(
            new AuditEntry(
                ActorUserId: null,
                "discovery.candidate.detected",
                "discovery",
                Metadata: new { type = candidate.Type, identifier = candidate.Identifier, suggestedPluginTypeId = candidate.SuggestedPluginTypeId }),
            CancellationToken.None);
    }

    private Task MakeRoomAsync(int wanted, DateTimeOffset now)
    {
        var quietSince = now + timeToLive - quietAfter;
        return RemoveAsync([.. LeastMissedFirst(held.Values.Where(candidate => candidate.ExpiresAt < quietSince))
            .Take(held.Count + wanted - limit)]);
    }

    private async Task<List<Candidate>> RemoveAsync(IReadOnlyCollection<Candidate> candidates)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        await using var scope = scopes.Open();
        var storage = scope.ServiceProvider.GetRequiredKeyedService<IObjectStorage>(StorageKey);
        var removable = new List<Candidate>();
        var stuck = new List<Candidate>();
        Exception? firstFailure = null;
        foreach (var candidate in candidates)
        {
            try
            {
                await storage.DeleteAsync(DiscoveredCandidate.MetadataKey(candidate.Type, candidate.Identifier));
                removable.Add(candidate);
            }
            catch (Exception failure)
            {
                stuck.Add(candidate);
                firstFailure ??= failure;
            }
        }

        if (firstFailure is not null)
        {
            LogNotRemoved(logger, firstFailure, stuck.Count);
        }

        if (removable.Count == 0)
        {
            return stuck;
        }

        var ids = removable.Select(candidate => candidate.Id).ToList();
        await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().DiscoveredCandidates
            .Where(row => ids.Contains(row.Id))
            .ExecuteDeleteAsync();
        foreach (var candidate in removable)
        {
            held.Remove((candidate.Type, candidate.Identifier));
        }

        return stuck;
    }

    private async Task KeepFailureAsync(Task save, DeviceSighting sighting, List<Exception> failures)
    {
        try
        {
            await save;
        }
        catch (Exception failure)
        {
            LogNotSaved(logger, failure, sighting.Type, sighting.Identifier);
            failures.Add(failure);
        }
    }

    private void ReportRefused(int refused)
    {
        if (refused > 0 && !isFull)
        {
            LogFull(logger, limit, refused);
        }

        isFull = refused > 0;
    }

    private static Task StoreMetadataAsync(IServiceProvider services, DeviceSighting sighting) =>
        services.GetRequiredKeyedService<IObjectStorage>(StorageKey).PutBytesAsync(
            DiscoveredCandidate.MetadataKey(sighting.Type, sighting.Identifier), Encoding.UTF8.GetBytes(sighting.MetadataJson));

    private static IOrderedEnumerable<Candidate> LeastMissedFirst(IEnumerable<Candidate> candidates) =>
        candidates.OrderBy(candidate => candidate.DismissedAt is not null).ThenBy(candidate => candidate.LastSeen);

    [LoggerMessage(Level = LogLevel.Error, Message = "The discovered device ({Type}, {Identifier}) could not be saved.")]
    private static partial void LogNotSaved(ILogger logger, Exception failure, string type, string identifier);

    [LoggerMessage(Level = LogLevel.Error, Message = "The stored details of {Count} discovered device(s) that are gone could not be deleted. They stay stored until the next scan.")]
    private static partial void LogNotRemoved(ILogger logger, Exception failure, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The list of discovered devices holds its limit of {Limit} (Discovery:MaxCandidates), all of them seen lately, so {Refused} further device(s) are not listed.")]
    private static partial void LogFull(ILogger logger, int limit, int refused);

    private sealed class Candidate(Guid id, string type, string identifier, DateTimeOffset firstSeen)
    {
        public Guid Id => id;

        public string Type => type;

        public string Identifier => identifier;

        public DateTimeOffset FirstSeen => firstSeen;

        public DateTimeOffset LastSeen { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }

        public DateTimeOffset? DismissedAt { get; set; }

        public string? SuggestedPluginTypeId { get; set; }

        public string Metadata { get; set; } = DiscoveryMetadata.None;

        public string? StoredMetadata { get; set; }

        public DateTimeOffset KeptUntil => ExpiresAt + (DismissedAt is null ? KeptAfterExpiry : DismissedKeptAfterExpiry);

        public HeldCandidate Shown() =>
            new(id, type, identifier, SuggestedPluginTypeId, Metadata, firstSeen, LastSeen, ExpiresAt, DismissedAt);
    }
}
