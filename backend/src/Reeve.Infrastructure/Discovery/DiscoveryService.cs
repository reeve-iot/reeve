using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.ObjectStorage;
using ApplicationAuditEntry = Reeve.Application.Auditing.AuditEntry;
using CandidateDto = Reeve.PluginAbstractions.Discovery.DiscoveredCandidate;
using CandidateEntity = Reeve.Domain.Entities.DiscoveredCandidate;

namespace Reeve.Infrastructure.Discovery;

public sealed partial class DiscoveryService : BackgroundService
{
    private static readonly TimeSpan AuditInterval = TimeSpan.FromHours(1);
    private readonly IServiceScopeFactory scopeFactory;
    private readonly ReadOnlyCollection<IDiscoveryProvider> providers;
    private readonly PluginRegistry pluginRegistry;
    private readonly IPluginInstanceManager pluginInstanceManager;
    private readonly DiscoveryOptions options;
    private readonly DomainMetrics metrics;
    private readonly ISafeModeState safeModeState;
    private readonly ISystemClock systemClock;
    private readonly ILogger<DiscoveryService> logger;

    private readonly ConcurrentDictionary<string, DateTimeOffset> lastAuditedAt = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset? lastSuccessfulScanUtc;

    public DiscoveryService(
        IServiceScopeFactory scopeFactory,
        IEnumerable<IDiscoveryProvider> providers,
        PluginRegistry pluginRegistry,
        IPluginInstanceManager pluginInstanceManager,
        IOptions<DiscoveryOptions> options,
        DomainMetrics metrics,
        ISafeModeState safeModeState,
        ISystemClock systemClock,
        ILogger<DiscoveryService> logger)
    {
        this.scopeFactory = scopeFactory;
        this.providers = providers.ToList().AsReadOnly();
        this.pluginRegistry = pluginRegistry;
        this.pluginInstanceManager = pluginInstanceManager;
        this.options = options.Value;
        this.metrics = metrics;
        this.safeModeState = safeModeState;
        this.systemClock = systemClock;
        this.logger = logger;
    }

    internal int AuditMapCount => lastAuditedAt.Count;

    public DateTimeOffset? LastSuccessfulScanUtc => lastSuccessfulScanUtc;

    internal IReadOnlyList<IDiscoveryProvider> GetActiveProviders() =>
        providers.Concat(pluginInstanceManager.GetDiscoveryProviders()).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (safeModeState.IsActive)
        {
            logger.LogInformation("Safe mode is active. DiscoveryService is idle.");
            return;
        }
        LogDiscoveryServiceStarting(logger, providers.Count, options.IntervalSeconds);

        if (providers.Count == 0)
        {
            logger.LogInformation("No discovery providers registered. DiscoveryService will idle.");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.IntervalSeconds));
        do
        {
            if (!stoppingToken.IsCancellationRequested)
            {
                await RunScanAsync(actorUserId: null, stoppingToken);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunScanAsync(Guid? actorUserId, CancellationToken cancellationToken)
    {
        var activeProviders = GetActiveProviders();

        var pluginProviderCount = activeProviders.Count - providers.Count;
        LogScanStarting(logger, activeProviders.Count, providers.Count, pluginProviderCount);
        PruneAuditMap(systemClock.UtcNow);

        foreach (var provider in activeProviders)
        {
            if (cancellationToken.IsCancellationRequested) break;

            var sw = Stopwatch.StartNew();
            try
            {
                var candidates = await provider.DiscoverAsync(cancellationToken);
                sw.Stop();

                metrics.RecordDiscoveryScanDuration(provider.ProviderType, sw.Elapsed.TotalSeconds);
                if (logger.IsEnabled(LogLevel.Debug))
                {
                    var elapsedSeconds = sw.Elapsed.TotalSeconds;
                    LogProviderReturned(logger, provider.ProviderType, candidates.Count, elapsedSeconds);
                }

                if (candidates.Count > 0)
                {
                    await PersistCandidatesAsync(candidates, actorUserId, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogScanCancelled(logger, provider.ProviderType);
                return;
            }
            catch (Exception ex)
            {
                sw.Stop();
                logger.LogError(ex, "Provider '{Provider}' threw an unhandled exception during discovery scan.", provider.ProviderType);

                await TryWriteAuditAsync(new ApplicationAuditEntry(
                    actorUserId,
                    "discovery.provider.error",
                    "discovery",
                    Metadata: new { provider = provider.ProviderType, error = ex.GetType().Name, message = ex.Message }),
                    cancellationToken);
            }
        }

        lastSuccessfulScanUtc = DateTimeOffset.UtcNow;
        logger.LogDebug("Discovery scan completed.");
    }

    private async Task PersistCandidatesAsync(
        IReadOnlyList<CandidateDto> rawCandidates,
        Guid? actorUserId,
        CancellationToken cancellationToken)
    {
        var matcherIndex = pluginRegistry.MatcherIndex;
        var candidates = rawCandidates.Select(c =>
        {
            var suggestedPluginTypeId = matcherIndex.Match(c);
            if (suggestedPluginTypeId != null && suggestedPluginTypeId != c.SuggestedPluginTypeId)
            {
                return c with { SuggestedPluginTypeId = suggestedPluginTypeId };
            }
            return c;
        }).ToList();

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<ISystemClock>();
        var discoveryStorage = scope.ServiceProvider.GetRequiredService<IObjectStorageProvider>().ForCore("discovery");

        var now = clock.UtcNow;
        var expiresAt = now.AddMinutes(options.CandidateTtlMinutes);

        foreach (var candidate in candidates)
        {
            try
            {
                var existing = await db.DiscoveredCandidates
                    .AsNoTracking()
                    .Where(e => e.Type == candidate.Type && e.Identifier == candidate.Identifier)
                    .Select(e => new { e.Id, e.SuggestedPluginTypeId })
                    .FirstOrDefaultAsync(cancellationToken);

                var isNew = existing == null;
                var metadataJson = SerializeMetadata(candidate.Metadata);
                var metadataBytes = Encoding.UTF8.GetBytes(metadataJson);
                var storageKey = CandidateEntity.MetadataKey(candidate.Type, candidate.Identifier);

                if (existing == null)
                {
                    await InsertCandidateAsync(db, discoveryStorage, candidate, storageKey, metadataBytes, now, expiresAt, cancellationToken);
                }
                else
                {
                    await UpdateCandidateAsync(db, discoveryStorage, candidate, existing.Id, storageKey, metadataBytes, now, expiresAt, cancellationToken);
                }

                if (isNew)
                {
                    await MaybeWriteDetectedAuditAsync(candidate, actorUserId, now, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to persist candidate ({Type}, {Identifier}).",
                    candidate.Type, candidate.Identifier);

                db.ChangeTracker.Clear();
            }
        }
    }

    private async Task InsertCandidateAsync(
        ReeveDbContext db,
        IObjectStorage discoveryStorage,
        CandidateDto candidate,
        string storageKey,
        byte[] metadataBytes,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var entity = new CandidateEntity(
            id: Guid.NewGuid(),
            type: candidate.Type,
            identifier: candidate.Identifier,
            suggestedPluginTypeId: candidate.SuggestedPluginTypeId,
            firstSeenUtc: now,
            lastSeenUtc: now,
            expiresAtUtc: expiresAt);

        db.DiscoveredCandidates.Add(entity);
        metrics.RecordDiscoveryCandidate(candidate.Type);

        await discoveryStorage.PutBytesAsync(storageKey, metadataBytes, options: null, ct: cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task UpdateCandidateAsync(
        ReeveDbContext db,
        IObjectStorage discoveryStorage,
        CandidateDto candidate,
        Guid existingId,
        string storageKey,
        byte[] metadataBytes,
        DateTimeOffset now,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken)
    {
        var oldMetadata = await discoveryStorage.GetBytesAsync(storageKey, cancellationToken);
        var metadataChanged = oldMetadata is null || !oldMetadata.AsSpan().SequenceEqual(metadataBytes);

        if (metadataChanged)
        {
            await discoveryStorage.PutBytesAsync(storageKey, metadataBytes, options: null, ct: cancellationToken);
        }

        await db.DiscoveredCandidates
            .Where(e => e.Id == existingId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(e => e.LastSeenUtc, now)
                .SetProperty(e => e.ExpiresAtUtc, expiresAt)
                .SetProperty(e => e.SuggestedPluginTypeId, candidate.SuggestedPluginTypeId), cancellationToken);
    }

    private void PruneAuditMap(DateTimeOffset now)
    {
        var retention = TimeSpan.FromMinutes(options.CandidateTtlMinutes);
        if (retention < AuditInterval) retention = AuditInterval;
        var cutoff = now - retention;
        foreach (var entry in lastAuditedAt)
        {
            if (entry.Value < cutoff) lastAuditedAt.TryRemove(entry);
        }
    }

    private async Task MaybeWriteDetectedAuditAsync(
        DiscoveredCandidate candidate,
        Guid? actorUserId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var key = $"{candidate.Type}::{candidate.Identifier}";
        var shouldAudit = !lastAuditedAt.TryGetValue(key, out var lastAt)
            || (now - lastAt) > AuditInterval;

        if (!shouldAudit)
        {
            return;
        }

        lastAuditedAt[key] = now;

        await TryWriteAuditAsync(new ApplicationAuditEntry(
            actorUserId,
            "discovery.candidate.detected",
            "discovery",
            Metadata: new
            {
                type = candidate.Type,
                identifier = candidate.Identifier,
                suggestedPluginTypeId = candidate.SuggestedPluginTypeId
            }),
            cancellationToken);
    }

    private async Task TryWriteAuditAsync(AuditEntry entry, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
            await auditWriter.WriteAsync(entry, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write discovery audit entry for action '{Action}'.", entry.Action);
        }
    }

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

    [LoggerMessage(Level = LogLevel.Information, Message = "DiscoveryService starting. Providers: {Count}. Interval: {Interval}s.")]
    private static partial void LogDiscoveryServiceStarting(ILogger logger, int count, int interval);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Discovery scan starting with {Count} provider(s) on this replica: {CoreCount} core + {PluginCount} contributed by plugin instances RUNNING HERE. Providers from plugin instances loaded only on a peer replica do not participate in this scan.")]
    private static partial void LogScanStarting(ILogger logger, int count, int coreCount, int pluginCount);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Provider '{Provider}' returned {Count} candidates in {Elapsed:F1}s.")]
    private static partial void LogProviderReturned(ILogger logger, string provider, int count, double elapsed);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Discovery scan cancelled during provider '{Provider}'.")]
    private static partial void LogScanCancelled(ILogger logger, string provider);
}
