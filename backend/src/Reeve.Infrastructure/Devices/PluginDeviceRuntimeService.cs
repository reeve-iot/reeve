using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.Grains;

using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;
using DomainDeviceCapabilityDto = Reeve.Domain.Entities.DeviceCapabilityDto;
using DomainMergeMatchKind = Reeve.Domain.Entities.MergeMatchKind;
using DomainSourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Infrastructure.Devices;

public sealed partial class PluginDeviceRuntimeService : IPluginDeviceRuntimeService
{
    private const string NewDeviceLockName = "device-merge-suggestions";

    private readonly ReeveDbContext dbContext;
    private readonly ISystemClock clock;
    private readonly ILogicalDeviceRealtimeNotifier notifier;
    private readonly IDeviceRealtimeNotifier availabilityNotifier;
    private readonly ILogger<PluginDeviceRuntimeService> logger;
    private readonly AutomationFreshnessOptions freshness;
    private readonly Plugins.DeviceIngestViewCache ingestViews;
    private readonly ILiveDeviceStates liveStates;

    public PluginDeviceRuntimeService(
        ReeveDbContext dbContext,
        ISystemClock clock,
        ILogicalDeviceRealtimeNotifier notifier,
        IDeviceRealtimeNotifier availabilityNotifier,
        ILogger<PluginDeviceRuntimeService> logger,
        Plugins.DeviceIngestViewCache ingestViews,
        ILiveDeviceStates liveStates,
        Microsoft.Extensions.Options.IOptions<AutomationFreshnessOptions>? freshnessOptions = null)
    {
        this.ingestViews = ingestViews;
        this.liveStates = liveStates;
        this.dbContext = dbContext;
        this.clock = clock;
        this.notifier = notifier;
        this.availabilityNotifier = availabilityNotifier;
        this.logger = logger;
        this.freshness = freshnessOptions?.Value ?? new AutomationFreshnessOptions();
    }

    public async Task<PluginDeviceRuntimeResolution> SyncDiscoveredDeviceAsync(
        PluginDeviceRuntimeDiscoveryRequest request,
        IReadOnlyCollection<ContractDeviceCapabilityDto> capabilities,
        ContractSourceHealth health,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default)
    {
        var now = clock.UtcNow;
        await RequirePluginInstanceAsync(request, cancellationToken);

        var externalId = NormalizeRequired(request.ExternalId, nameof(request.ExternalId));
        _ = NormalizeRequired(request.SourceUniqueKey, nameof(request.SourceUniqueKey));
        var deviceType = NormalizeRequired(request.DeviceType, nameof(request.DeviceType));
        var friendlyName = BoundedText.Cap(NormalizeRequired(request.FriendlyName, nameof(request.FriendlyName)), LogicalDevice.MaxFriendlyNameLength);
        var firmwareVersion = NormalizeOptional(request.FirmwareVersion);

        LogicalDevice aggregate;
        DeviceSource source;
        string previousFriendlyName;
        DeviceAvailability? previousAvailability;
        Guid? previousActiveSourceId;
        bool createdLogicalDevice, createdDeviceSource;
        var baseNow = now;
        UnwrittenDeviceStates unwritten;
        for (var attempt = 0; ; attempt++)
        {
            now = baseNow;
            createdLogicalDevice = false;
            createdDeviceSource = false;
            unwritten = liveStates.Unwritten();

            var (found, foundSource) = await FindBySourceAsync(request.PluginInstanceId, externalId, cancellationToken);

            previousAvailability = found?.Availability;
            previousActiveSourceId = found?.ActiveSourceId;
            if (found != null)
            {
                now = EnsureMonotonicTimestamp(now, found.UpdatedAtUtc);
            }

            if (found == null)
            {
                foundSource = new DeviceSource(request.PluginInstanceId, externalId, deviceType, firmwareVersion, now);
                found = new LogicalDevice(Guid.NewGuid(), deviceType, friendlyName, null, foundSource, now);
                dbContext.LogicalDevices.Add(found);
                createdLogicalDevice = true;
                createdDeviceSource = true;
            }
            else if (foundSource == null)
            {
                foundSource = new DeviceSource(request.PluginInstanceId, externalId, deviceType, firmwareVersion, now);
                found.AttachSource(foundSource, now);
                createdDeviceSource = true;
            }

            aggregate = found;
            source = foundSource;

            ApplyReportedDeviceType(request, aggregate, source, externalId, deviceType, createdDeviceSource, now);

            var domainCapabilities = capabilities
                .Select(capability => new DomainDeviceCapabilityDto(capability.CapabilityKey, capability.DisplayName, capability.IsControllable))
                .ToList();

            previousFriendlyName = aggregate.FriendlyName;
            aggregate.RecordSourceReportedName(source.Id, ReportedNameOf(request, friendlyName, externalId, source), now);

            aggregate.RecordSourceCapabilities(source.Id, domainCapabilities, now);
            RecordHealth(aggregate, source.Id, (DomainSourceHealth)health, now);

            try
            {
                await SaveSyncedDeviceAsync(aggregate, createdLogicalDevice, now, cancellationToken);
                break;
            }
            catch (DbUpdateException race) when (attempt == 0 && createdDeviceSource && IsDeviceSourceKeyViolation(race))
            {
                DetachFailedSync(aggregate);
            }
        }

        if (createdDeviceSource)
        {
            ingestViews.InvalidateSourceLookup(request.PluginInstanceId, externalId);
        }

        await NotifyChangedAsync(aggregate, unwritten, previousAvailability, deferPush, cancellationToken);

        if (!string.Equals(previousFriendlyName, aggregate.FriendlyName, StringComparison.Ordinal))
        {
            LogFriendlyNameFollowsPrimary(logger, aggregate.Id, previousFriendlyName, aggregate.FriendlyName);
        }

        return new PluginDeviceRuntimeResolution(
            aggregate.Id,
            source.Id,
            source.ExternalId,
            createdLogicalDevice,
            createdDeviceSource)
        {
            ActiveSourceSwitched = !createdLogicalDevice
                && ActiveSourceSelection.Switched(previousActiveSourceId, aggregate.ActiveSourceId),
        };
    }

    private async Task<(LogicalDevice? Device, DeviceSource? Source)> FindBySourceAsync(
        Guid pluginInstanceId, string externalId, CancellationToken cancellationToken)
    {
        var found = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(
                d => d.Sources.Any(s => s.PluginInstanceId == pluginInstanceId && s.ExternalId == externalId),
                cancellationToken);
        return (found, found?.Sources.First(s => s.PluginInstanceId == pluginInstanceId && s.ExternalId == externalId));
    }

    private async Task SaveSyncedDeviceAsync(
        LogicalDevice aggregate, bool createdLogicalDevice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var newDevice = createdLogicalDevice ? await LockNewDeviceAsync(cancellationToken) : null;
        await dbContext.SaveChangesAsync(cancellationToken);
        if (createdLogicalDevice)
        {
            await GenerateMergeSuggestionsAsync(aggregate, now, cancellationToken);
        }

        if (newDevice is not null)
        {
            await newDevice.CommitAsync(cancellationToken);
        }
    }

    private async Task<IDbContextTransaction?> LockNewDeviceAsync(CancellationToken cancellationToken)
    {
        if (!dbContext.Database.IsNpgsql())
        {
            return null;
        }

        var transaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await dbContext.Database.AdvisoryXactLockAsync(
            AdvisoryLockKey.FromHashedText(NewDeviceLockName), cancellationToken: cancellationToken);
        return transaction;
    }

    private async Task RequirePluginInstanceAsync(PluginDeviceRuntimeDiscoveryRequest request, CancellationToken cancellationToken)
    {
        var pluginInstanceExists = await dbContext.PluginInstances
            .AnyAsync(instance => instance.Id == request.PluginInstanceId, cancellationToken);
        if (!pluginInstanceExists)
        {
            logger.LogWarning(
                "Skipping discovered device {ExternalId} because plugin instance {PluginInstanceId} no longer exists.",
                request.ExternalId,
                request.PluginInstanceId);
            throw new InvalidOperationException($"Plugin instance {request.PluginInstanceId} no longer exists.");
        }
    }

    private void ApplyReportedDeviceType(
        PluginDeviceRuntimeDiscoveryRequest request,
        LogicalDevice aggregate,
        DeviceSource source,
        string externalId,
        string deviceType,
        bool createdDeviceSource,
        DateTimeOffset now)
    {
        if (request.DescriptorFollows && !createdDeviceSource && source.DeviceType != deviceType && aggregate.DeviceType == "Unknown" && aggregate.Sources.Count == 1)
        {
            aggregate.ReclassifySingleSource(source.Id, deviceType, now);
        }
        else if (!createdDeviceSource && source.DeviceType != deviceType)
        {
            if (request.DescriptorFollows)
                LogTypeTransitionDeferred(logger, externalId, deviceType, aggregate.Id, aggregate.DeviceType);
            else
                logger.LogWarning("Source {ExternalId} reports {NewType} without a descriptor; logical device {LogicalId} stays {OldType}.",
                    externalId, deviceType, aggregate.Id, aggregate.DeviceType);
        }
    }

    private static bool IsDeviceSourceKeyViolation(DbUpdateException exception)
        => exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_device_sources_PluginInstanceId_ExternalId" };

    private void DetachFailedSync(LogicalDevice aggregate)
    {
        foreach (var entry in dbContext.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added).ToList())
            entry.State = EntityState.Detached;
        foreach (var source in aggregate.Sources.ToList())
        {
            if (source.CurrentState is { } state) dbContext.Entry(state).State = EntityState.Detached;
            dbContext.Entry(source).State = EntityState.Detached;
        }

        dbContext.Entry(aggregate).State = EntityState.Detached;
    }

    private async Task GenerateMergeSuggestionsAsync(
        LogicalDevice newDevice,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var normalizedNew = NormalizeFriendlyNameForMerge(newDevice.FriendlyName);

        var newHwIds = ExtractHardwareIdentities(newDevice.Sources.Select(s => s.ExternalId));

        var candidates = await dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => d.Id != newDevice.Id && d.RetiredAtUtc == null)
            .Select(d => new
            {
                d.Id,
                d.FriendlyName,
                ExternalIds = d.Sources.Select(s => s.ExternalId).ToList()
            })
            .ToListAsync(cancellationToken);

        foreach (var candidate in candidates)
        {
            if (!TryMatchCandidate(newHwIds, normalizedNew, candidate.FriendlyName, candidate.ExternalIds, out var matchKind, out var matchValue))
                continue;

            TryAddMergeSuggestion(newDevice.Id, candidate.Id, matchKind, matchValue, now);
        }

        if (dbContext.ChangeTracker.HasChanges())
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private static bool TryMatchCandidate(
        HashSet<HardwareIdentity> newHwIds,
        string normalizedNew,
        string candidateFriendlyName,
        List<string> candidateExternalIds,
        out DomainMergeMatchKind matchKind,
        [NotNullWhen(true)] out string? matchValue)
    {
        var candidateHwIds = ExtractHardwareIdentities(candidateExternalIds);

        if (newHwIds.Count > 0 && candidateHwIds.Count > 0)
        {
            var shared = newHwIds.FirstOrDefault(id => candidateHwIds.Contains(id));
            matchKind = shared.Kind;
            matchValue = shared.Value;
            return shared.Value is not null;
        }

        matchKind = default;
        matchValue = null;
        if (string.IsNullOrEmpty(normalizedNew)) return false;
        var normalizedCandidate = NormalizeFriendlyNameForMerge(candidateFriendlyName);
        if (string.IsNullOrEmpty(normalizedCandidate)) return false;
        if (!string.Equals(normalizedNew, normalizedCandidate, StringComparison.OrdinalIgnoreCase)) return false;
        matchKind = DomainMergeMatchKind.Name;
        matchValue = normalizedNew;
        return true;
    }

    private void TryAddMergeSuggestion(Guid newDeviceId, Guid candidateId, DomainMergeMatchKind matchKind, string matchValue, DateTimeOffset now)
    {
        try
        {
            var suggestion = new MergeSuggestion(
                newDeviceId,
                candidateId,
                matchKind,
                matchValue,
                now);
            dbContext.MergeSuggestions.Add(suggestion);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Skipping merge suggestion for devices {A} / {B}: {Reason}",
                newDeviceId, candidateId, ex.Message);
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{2}(?:[:-][0-9A-Fa-f]{2}){5}(?![0-9A-Fa-f])")]
    private static partial System.Text.RegularExpressions.Regex MacPattern { get; }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![0-9A-Za-z])0[xX][0-9A-Fa-f]{16}(?![0-9A-Za-z])")]
    private static partial System.Text.RegularExpressions.Regex IeeePattern { get; }

    private readonly record struct HardwareIdentity(DomainMergeMatchKind Kind, string Value);

    private static HashSet<HardwareIdentity> ExtractHardwareIdentities(IEnumerable<string> externalIds)
    {
        var result = new HashSet<HardwareIdentity>();
        foreach (var raw in externalIds)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            foreach (System.Text.RegularExpressions.Match m in MacPattern.Matches(raw))
            {
                var hex = m.Value.Replace(":", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                var canonical = string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
                result.Add(new HardwareIdentity(DomainMergeMatchKind.Mac, canonical));
            }

            foreach (System.Text.RegularExpressions.Match m in IeeePattern.Matches(raw))
            {
                result.Add(new HardwareIdentity(DomainMergeMatchKind.Ieee, m.Value.ToLowerInvariant()));
            }
        }

        return result;
    }

    private static string NormalizeFriendlyNameForMerge(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public async Task<PluginDeviceRuntimeResolution?> FindByExternalIdAsync(
        Guid pluginInstanceId,
        string externalId,
        CancellationToken cancellationToken = default)
    {
        var normalizedExternalId = NormalizeRequired(externalId, nameof(externalId));
        var found = await dbContext.DeviceSources
            .AsNoTracking()
            .Where(s => s.PluginInstanceId == pluginInstanceId && s.ExternalId == normalizedExternalId)
            .Select(s => new { s.Id, s.ExternalId, LogicalDeviceId = EF.Property<Guid?>(s, "LogicalDeviceId") })
            .FirstOrDefaultAsync(cancellationToken);

        return found?.LogicalDeviceId is not { } ownerId
            ? null
            : new PluginDeviceRuntimeResolution(ownerId, found.Id, found.ExternalId, false, false);
    }

    public async Task<bool> RecordSourceHealthAsync(
        Guid logicalDeviceId,
        Guid sourceId,
        ContractSourceHealth health,
        DateTimeOffset? timestamp = null,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default)
    {
        var unwritten = liveStates.Unwritten();
        var aggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken);

        if (aggregate == null)
        {
            return false;
        }

        var now = EnsureMonotonicTimestamp(timestamp ?? clock.UtcNow, aggregate.UpdatedAtUtc);
        var previousAvailability = aggregate.Availability;
        var previousActiveSourceId = aggregate.ActiveSourceId;

        try
        {
            RecordHealth(aggregate, sourceId, (DomainSourceHealth)health, now);
            await dbContext.SaveChangesAsync(cancellationToken);
            await NotifyChangedAsync(aggregate, unwritten, previousAvailability, deferPush, cancellationToken);
            return ActiveSourceSelection.Switched(previousActiveSourceId, aggregate.ActiveSourceId);
        }
        catch (InvalidLogicalDeviceOperationDomainException ex)
        {
            logger.LogWarning(ex, "Skipping source health update for logical device {LogicalDeviceId}: UpdatedAtUtc {UpdatedAtUtc:O} is ahead of incoming timestamp {NowUtc:O}.", logicalDeviceId, aggregate.UpdatedAtUtc, now);
        }
        catch (SourceNotFoundDomainException ex)
        {
            logger.LogWarning(ex, "Logical device runtime source health update skipped because source {SourceId} was not found on logical device {LogicalDeviceId}.", sourceId, logicalDeviceId);
        }

        return false;
    }

    public async Task NotifyRehomedAsync(
        Guid oldDeviceId,
        Guid targetDeviceId,
        DeviceAvailability? oldPreviousAvailability = null,
        DeviceAvailability? targetPreviousAvailability = null,
        Action<Func<CancellationToken, Task>>? deferPush = null,
        CancellationToken cancellationToken = default)
    {
        var previousById = new Dictionary<Guid, DeviceAvailability?>
        {
            [oldDeviceId] = oldPreviousAvailability,
            [targetDeviceId] = targetPreviousAvailability,
        };
        foreach (var (id, previous) in previousById)
        {
            var unwritten = liveStates.Unwritten();
            var aggregate = await dbContext.LogicalDevices.AsNoTracking().Include(device => device.Sources)
                .ThenInclude(source => source.CurrentState).SingleOrDefaultAsync(device => device.Id == id, cancellationToken);
            if (aggregate is not null) await NotifyChangedAsync(aggregate, unwritten, previous, deferPush, cancellationToken);
        }
    }

    private async Task NotifyChangedAsync(
        LogicalDevice aggregate,
        UnwrittenDeviceStates unwritten,
        DeviceAvailability? previousAvailability,
        Action<Func<CancellationToken, Task>>? deferPush,
        CancellationToken cancellationToken)
    {
        try
        {
            var changed = new LogicalDeviceChangedEvent(aggregate.Id, aggregate.ToDto(clock.UtcNow, freshness, unwritten));
            await PushAsync(ct => notifier.NotifyLogicalDeviceChangedAsync(changed, ct));
            if (previousAvailability is { } previous && previous != aggregate.Availability)
            {
                var availabilityChanged = new DeviceAvailabilityChangedEvent(
                    aggregate.Id, aggregate.Availability.ToString(), aggregate.UpdatedAtUtc);
                await PushAsync(ct => availabilityNotifier.NotifyDeviceAvailabilityChangedAsync(availabilityChanged, ct));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send logical device runtime notification for {LogicalDeviceId}.", aggregate.Id);
        }

        async Task PushAsync(Func<CancellationToken, Task> push)
        {
            if (deferPush is null)
                await push(cancellationToken);
            else
                deferPush(push);
        }
    }

    private void RecordHealth(LogicalDevice aggregate, Guid sourceId, DomainSourceHealth health, DateTimeOffset now)
    {
        var held = aggregate.Sources.FirstOrDefault(s => s.Id == sourceId && s.OfflineByHost);
        aggregate.RecordSourceHealth(sourceId, health, now);
        if (held is not null)
            dbContext.Entry(held).Property(s => s.Health).IsModified = true;
    }

    private static DateTimeOffset EnsureMonotonicTimestamp(DateTimeOffset candidate, DateTimeOffset lowerBound)
        => lowerBound > candidate ? lowerBound : candidate;

    private static string? ReportedNameOf(PluginDeviceRuntimeDiscoveryRequest request, string name, string externalId, DeviceSource source) =>
        request.FriendlyNameIsFallback || string.Equals(name, externalId, StringComparison.Ordinal)
            ? source.ReportedName
            : name;

    private static string NormalizeRequired(string value, string paramName)
    {
        return string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", paramName)
            : value.Trim();
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Source {ExternalId} reports {NewType} for logical device {LogicalId} ({OldType}); the model gate decides the type transition.")]
    private static partial void LogTypeTransitionDeferred(ILogger logger, string externalId, string newType, Guid logicalId, string oldType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Logical device {LogicalDeviceId} follows its primary source's reported name: '{OldName}' -> '{NewName}'.")]
    private static partial void LogFriendlyNameFollowsPrimary(ILogger logger, Guid logicalDeviceId, string oldName, string newName);
}
