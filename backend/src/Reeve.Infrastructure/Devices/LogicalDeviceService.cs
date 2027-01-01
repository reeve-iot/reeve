using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Application.Generations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Common;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Domain;
using Reeve.Domain.Entities;
using Reeve.Application.Household;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.Grains;

using ContractFailoverPolicy = Reeve.Contracts.Devices.FailoverPolicy;
using DomainFailoverPolicy = Reeve.Domain.Entities.FailoverPolicy;

namespace Reeve.Infrastructure.Devices;

public sealed partial class LogicalDeviceService : ILogicalDeviceService
{
    private const string DevicesAuditEntityType = "devices";
    private const string LogicalDeviceIdProperty = "LogicalDeviceId";

    public LogicalDeviceService(
        ReeveDbContext dbContext,
        IDeviceModelGate modelGate,
        IDeviceModelJobSignal modelJobSignal,
        ISystemClock clock,
        ILogicalDeviceRealtimeNotifier notifier,
        ILogger<LogicalDeviceService> logger,
        ICurrentUserAccessor currentUserAccessor,
        IAuthorizationService authorizationService,
        IDeviceModelAlerts deviceAlerts,
        ISourceRemovalNotifier sourceRemovals,
        IWorkflowDraftRewriter drafts,
        ILiveDeviceStates liveStates,
        IActiveSourceSwitches switches,
        IDeviceDefinitionAnnouncer definitions,
        IConfigView<PluginConfig> pluginConfig,
        IDeviceViewerSnapshotProvider viewerSnapshots,
        Microsoft.Extensions.Options.IOptions<AutomationFreshnessOptions>? freshnessOptions = null)
    {
        this.dbContext = dbContext;
        this.pluginConfig = pluginConfig;
        this.modelGate = modelGate;
        this.modelJobSignal = modelJobSignal;
        this.clock = clock;
        this.liveStates = liveStates;
        this.switches = switches;
        this.definitions = definitions;
        this.notifier = notifier;
        this.viewerSnapshots = viewerSnapshots;
        this.logger = logger;
        this.currentUserAccessor = currentUserAccessor;
        this.authorizationService = authorizationService;
        this.freshness = freshnessOptions?.Value ?? new AutomationFreshnessOptions();
        this.deviceAlerts = deviceAlerts;
        this.sourceRemovals = sourceRemovals;
        this.drafts = drafts;
    }

    private readonly ReeveDbContext dbContext;
    private readonly IConfigView<PluginConfig> pluginConfig;
    private readonly IDeviceModelGate modelGate;
    private readonly IDeviceModelJobSignal modelJobSignal;
    private readonly ISystemClock clock;
    private readonly ILiveDeviceStates liveStates;
    private readonly IActiveSourceSwitches switches;
    private readonly IDeviceDefinitionAnnouncer definitions;
    private readonly ILogicalDeviceRealtimeNotifier notifier;
    private readonly IDeviceViewerSnapshotProvider viewerSnapshots;
    private readonly ILogger<LogicalDeviceService> logger;
    private readonly ICurrentUserAccessor currentUserAccessor;
    private readonly IAuthorizationService authorizationService;
    private readonly AutomationFreshnessOptions freshness;
    private readonly IDeviceModelAlerts deviceAlerts;
    private readonly ISourceRemovalNotifier sourceRemovals;
    private readonly IWorkflowDraftRewriter drafts;

    public async Task<LogicalDeviceDto> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureCanViewAsync(id, cancellationToken);
        var unwritten = liveStates.Unwritten();
        var aggregate = await dbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

        if (aggregate == null) throw new LogicalDeviceNotFoundException(id);

        var plugins = pluginConfig.Current;
        async Task<IReadOnlySet<Guid>> Viewable(IReadOnlyCollection<Guid> ids)
        {
            var visible = new HashSet<Guid>();
            foreach (var replacementId in ids)
                if (await CanViewAsync(replacementId, cancellationToken)) visible.Add(replacementId);
            return visible;
        }
        var replacements = await ReadReplacementsAsync([aggregate], Viewable, cancellationToken);
        return WithReplacement(aggregate.ToDto(clock.UtcNow, freshness, unwritten, plugins), aggregate, replacements);
    }

    public async Task<IReadOnlyList<SourceRemovalNoticeDto>> GetRemovalNoticesAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureCanViewAsync(id, cancellationToken);
        if (!await dbContext.LogicalDevices.AsNoTracking().AnyAsync(d => d.Id == id, cancellationToken))
            throw new LogicalDeviceNotFoundException(id);
        var rows = await dbContext.DeviceSources
            .AsNoTracking()
            .Where(s => EF.Property<Guid>(s, LogicalDeviceIdProperty) == id)
            .OrderBy(s => s.Priority)
            .Select(s => new { s.PluginInstanceId, s.ExternalId })
            .ToListAsync(cancellationToken);
        return await DescribeRemovalAsync(rows.Select(r => new RemovedDeviceSource(r.PluginInstanceId, r.ExternalId)).ToList(), cancellationToken);
    }

    public async Task<IReadOnlyList<SourceRemovalNoticeDto>> GetSourceRemovalNoticesAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var source = await dbContext.DeviceSources
            .AsNoTracking()
            .Where(s => s.Id == sourceId)
            .Select(s => new { LogicalDeviceId = EF.Property<Guid>(s, LogicalDeviceIdProperty), s.PluginInstanceId, s.ExternalId })
            .FirstOrDefaultAsync(cancellationToken);
        if (source is null) throw new DeviceSourceNotFoundException(Guid.Empty, sourceId);

        await EnsureCanViewAsync(source.LogicalDeviceId, cancellationToken);
        return await DescribeRemovalAsync([new RemovedDeviceSource(source.PluginInstanceId, source.ExternalId)], cancellationToken);
    }

    private async Task<IReadOnlyList<SourceRemovalNoticeDto>> DescribeRemovalAsync(
        IReadOnlyList<RemovedDeviceSource> sources, CancellationToken cancellationToken)
    {
        if (sources.Count == 0) return [];
        var plugins = pluginConfig.Current;
        var described = await Task.WhenAll(sources.Select(source => sourceRemovals.DescribeAsync(source, cancellationToken)));
        var notices = new List<SourceRemovalNoticeDto>();
        var seen = new HashSet<(string PluginTypeId, string Notice)>();
        for (var index = 0; index < sources.Count; index++)
        {
            var notice = described[index];
            if (string.IsNullOrEmpty(notice)) continue;
            var (typeId, displayName) = plugins.AttributionOf(sources[index].PluginInstanceId);
            var pluginKey = typeId ?? sources[index].PluginInstanceId.ToString();
            if (!seen.Add((pluginKey, notice))) continue;
            notices.Add(new SourceRemovalNoticeDto(displayName ?? "", notice));
        }
        return notices;
    }

    public async Task<PagedResult<LogicalDeviceDto>> ListAsync(LogicalDeviceListFilter filter, CancellationToken cancellationToken = default)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue)
        {
            return new PagedResult<LogicalDeviceDto>(new List<LogicalDeviceDto>(), 0, filter.PageIndex, filter.PageSize);
        }

        var accessibleFilter = await authorizationService.GetAccessibleDevicesFilterAsync(userId.Value, cancellationToken);

        HashSet<Guid> accessibleIds;
        if (accessibleFilter is not null)
        {
            accessibleIds = (await dbContext.LogicalDevices
                .AsNoTracking()
                .Where(accessibleFilter)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
        }
        else
        {
            logger.LogWarning("Authorization service returned null accessible filter for user {UserId}; falling back to per-device checks.", userId.Value);
            var allDeviceIds = await dbContext.LogicalDevices.AsNoTracking().Select(d => d.Id).ToListAsync(cancellationToken);
            accessibleIds = new HashSet<Guid>();
            foreach (var id in allDeviceIds)
            {
                var access = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, id, cancellationToken);
                if (access.CanView)
                {
                    accessibleIds.Add(id);
                }
            }
        }

        var principal = currentUserAccessor.Principal;
        if (principal is not null)
        {
            var withinScope = await authorizationService.FilterDevicesWithinPatScopeAsync(
                principal, accessibleIds.ToArray(), cancellationToken);
            accessibleIds.IntersectWith(withinScope);
        }

        var query = dbContext.LogicalDevices
            .AsNoTracking()
            .Where(d => accessibleIds.Contains(d.Id))
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .AsSplitQuery()
            .AsQueryable();

        if (filter.RoomId.HasValue)
            query = query.Where(d => d.RoomId == filter.RoomId);

        if (!string.IsNullOrWhiteSpace(filter.DeviceType))
            query = query.Where(d => d.DeviceType == filter.DeviceType);

        if (!string.IsNullOrWhiteSpace(filter.SearchTerm))
        {
            var term = filter.SearchTerm.Trim().ToLower();
            query = query.Where(d => d.FriendlyName.ToLower().Contains(term));
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var (pageIndex, pageSize) = Paging.ClampPageIndex(filter.PageIndex, filter.PageSize, 1000);

        var unwritten = liveStates.Unwritten();
        var items = await query
            .OrderBy(d => d.FriendlyName)
            .ThenBy(d => d.Id)
            .ApplyPageIndex(pageIndex, pageSize, 1000)
            .ToListAsync(cancellationToken);

        var now = clock.UtcNow;
        var plugins = pluginConfig.Current;
        var replacements = await ReadReplacementsAsync(items, ids => Task.FromResult<IReadOnlySet<Guid>>(ids.Where(accessibleIds.Contains).ToHashSet()), cancellationToken);
        return new PagedResult<LogicalDeviceDto>(
            items.Select(i => WithReplacement(i.ToDto(now, freshness, unwritten, plugins), i, replacements)).ToList(),
            totalCount,
            pageIndex,
            pageSize
        );
    }

    private Task<ReplacementLookup> ReadReplacementsAsync(IEnumerable<LogicalDevice> devices,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlySet<Guid>>> viewable, CancellationToken cancellationToken) =>
        ReplacementLookup.ReadAsync(dbContext, devices, viewable, cancellationToken);

    private static LogicalDeviceDto WithReplacement(LogicalDeviceDto dto, LogicalDevice device, ReplacementLookup replacements) =>
        replacements.TryGetVisible(device, out var id, out var name)
            ? dto with { ReplacedByDeviceId = id, ReplacedByFriendlyName = name }
            : dto with { ReplacementRemoved = replacements.IsRemoved(device) };

    private async Task<bool> CanViewAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        if (currentUserAccessor.UserId is not { } userId) return false;
        if (!(await authorizationService.GetEffectiveDeviceAccessAsync(userId, deviceId, cancellationToken)).CanView) return false;
        return currentUserAccessor.Principal is not { } principal
            || (await authorizationService.FilterDevicesWithinPatScopeAsync(principal, [deviceId], cancellationToken)).Contains(deviceId);
    }

    public async Task<Guid> MergeAsync(Guid targetId, Guid sourceLogicalDeviceId, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(targetId, cancellationToken);
        await EnsureCanManageAsync(sourceLogicalDeviceId, cancellationToken);

        if (targetId == sourceLogicalDeviceId)
            throw new LogicalDeviceMergeRejectedException(targetId, sourceLogicalDeviceId, "Cannot merge a device into itself.");

        var (transaction, lockedWorkflowIds) = await BeginMergeTransactionAsync(targetId, sourceLogicalDeviceId, cancellationToken);
        await using var disposeTransaction = transaction;

        var target = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .Include(d => d.ChannelLabels)
            .FirstOrDefaultAsync(d => d.Id == targetId, cancellationToken);
        if (target == null) throw new LogicalDeviceNotFoundException(targetId);

        var sourceAggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
            .Include(d => d.ChannelLabels)
            .FirstOrDefaultAsync(d => d.Id == sourceLogicalDeviceId, cancellationToken);
        if (sourceAggregate == null) throw new LogicalDeviceNotFoundException(sourceLogicalDeviceId);
        if (target.IsRetired || sourceAggregate.IsRetired)
            throw new LogicalDeviceMergeRejectedException(targetId, sourceLogicalDeviceId, "Retired devices cannot be merged.");

        var reparentedSourceIds = new HashSet<Guid>();
        var attachRecorded = false;
        var previousActiveSourceId = target.ActiveSourceId;
        var now = EnsureMonotonicTimestamp(clock.UtcNow, target.UpdatedAtUtc, sourceAggregate.UpdatedAtUtc);
        try
        {
            foreach (var source in sourceAggregate.Sources.OrderBy(s => s.Priority).ToList())
            {
                target.AttachSource(source, now);
                reparentedSourceIds.Add(source.Id);
                attachRecorded |= await modelGate.RecordSourceAttachedInTransactionAsync(targetId, source.Id, cancellationToken);
            }
        }
        catch (MismatchedDeviceTypeDomainException ex)
        {
            throw new LogicalDeviceMergeRejectedException(targetId, sourceLogicalDeviceId, ex.Message, ex);
        }
        catch (SourceAlreadyExistsDomainException ex)
        {
            throw new LogicalDeviceMergeRejectedException(targetId, sourceLogicalDeviceId, ex.Message, ex);
        }

        var sourceLabels = sourceAggregate.ChannelLabels.ToList();
        dbContext.DeviceChannelLabels.RemoveRange(sourceLabels);
        foreach (var row in sourceLabels)
        {
            var targetAlreadyCarries = target.ChannelLabels.Any(t =>
                string.Equals(t.CapabilityKey, row.CapabilityKey, StringComparison.Ordinal)
                && t.ChannelIndex == row.ChannelIndex);
            if (targetAlreadyCarries) continue;

            dbContext.DeviceChannelLabels.Add(
                new DeviceChannelLabel(Guid.NewGuid(), targetId, row.CapabilityKey, row.ChannelIndex, row.FriendlyName));
        }

        foreach (var stateEntry in dbContext.ChangeTracker.Entries<DeviceCurrentState>()
                     .Where(e => reparentedSourceIds.Contains(e.Entity.DeviceSourceId))
                     .ToList())
        {
            stateEntry.State = EntityState.Detached;
        }

        var sourceViewers = viewerSnapshots.TryGetViewers(sourceLogicalDeviceId);
        var repointed = await MergedDeviceReferences.RepointAsync(dbContext, drafts, sourceLogicalDeviceId, targetId, lockedWorkflowIds, now,
            cancellationToken);
        await LogicalDeviceRemoval.RemoveAsync(dbContext, sourceAggregate, cancellationToken);
        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            throw new DuplicateResourceException("A per-gang friendly name for that channel already exists on the target device.");
        }
        await transaction.CommitAsync(cancellationToken);
        LogMergeOutcome(sourceLogicalDeviceId, targetId, repointed);
        if (attachRecorded) modelJobSignal.Pulse();
        await AnnounceMergedAsync(target, previousActiveSourceId);

        await NotifyChangedAsync(await GetDtoByIdAsync(targetId, cancellationToken), cancellationToken);
        await NotifyRemovedAsync(sourceLogicalDeviceId, sourceViewers, cancellationToken);
        await deviceAlerts.SyncDevicesAsync([sourceLogicalDeviceId, targetId], cancellationToken);

        return targetId;
    }

    private void LogMergeOutcome(Guid sourceLogicalDeviceId, Guid targetId, MergedReferenceOutcome outcome)
    {
        foreach (var skipped in outcome.SkippedDrafts)
            logger.LogWarning("Merge of {SourceDeviceId} into {TargetDeviceId}: {Skipped}", sourceLogicalDeviceId, targetId, skipped);
        foreach (var action in outcome.DroppedSceneActions)
            LogMergeDroppedAction(logger, sourceLogicalDeviceId, targetId, action.ActionId, action.CapabilityKey, action.SceneId);
        if (outcome.StayingHelpers.Count > 0 && logger.IsEnabled(LogLevel.Information))
        {
            var helperNames = string.Join(", ", outcome.StayingHelpers.Select(helper => $"'{helper.Name}' ({helper.Id})"));
            LogMergeDeletedHelpers(logger, sourceLogicalDeviceId, targetId, helperNames);
        }
    }

    private async Task<(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction Transaction, IReadOnlyList<Guid> LockedWorkflowIds)> BeginMergeTransactionAsync(
        Guid targetId, Guid sourceLogicalDeviceId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            try
            {
                var locked = await SourceIdsOfAsync(sourceLogicalDeviceId, cancellationToken);
                await modelGate.LockForModelChangeAsync(locked, [targetId, sourceLogicalDeviceId], cancellationToken);
                await DeviceModelAdvisoryLocks.AcquireAsync(dbContext, [targetId, sourceLogicalDeviceId], cancellationToken);
                var workflowIds = await drafts.CandidatesAsync([sourceLogicalDeviceId], cancellationToken);
                await DeviceModelAdvisoryLocks.AcquireWorkflowAsync(dbContext, workflowIds, cancellationToken);
                foreach (var id in new[] { targetId, sourceLogicalDeviceId }.Order())
                {
                    if (id == sourceLogicalDeviceId)
                        await dbContext.Database.ExecuteSqlAsync(
                            $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR UPDATE", cancellationToken);
                    else
                        await dbContext.Database.ExecuteSqlAsync(
                            $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {id} FOR NO KEY UPDATE", cancellationToken);
                }
                if ((await SourceIdsOfAsync(sourceLogicalDeviceId, cancellationToken)).All(locked.Contains)) return (transaction, workflowIds);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
            await transaction.DisposeAsync();
        }
        throw new InvalidOperationException($"Device {sourceLogicalDeviceId} kept gaining sources while its merge was locking.");
    }

    private Task<List<Guid>> SourceIdsOfAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        dbContext.DeviceSources.AsNoTracking()
            .Where(source => EF.Property<Guid>(source, LogicalDeviceIdProperty) == logicalDeviceId)
            .Select(source => source.Id).ToListAsync(cancellationToken);

    public async Task<DetachedLogicalDeviceDto> DetachSourceAsync(Guid logicalDeviceId, Guid sourceId, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);

        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await modelGate.LockForModelChangeAsync([sourceId], [logicalDeviceId], cancellationToken);
        await dbContext.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {logicalDeviceId} FOR NO KEY UPDATE", cancellationToken);
        var aggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken);
        if (aggregate == null) throw new LogicalDeviceNotFoundException(logicalDeviceId);

        var now = EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc);
        var previousActiveSourceId = aggregate.ActiveSourceId;
        var modelRemovalRecorded = false;
        try
        {
            var detachedSource = aggregate.DetachSource(sourceId, now);
            if (aggregate.Sources.Count > 0)
            {
                await modelGate.RecordSourceRemovedInTransactionAsync(logicalDeviceId, sourceId, cancellationToken);
                modelRemovalRecorded = true;
            }

            var newId = Guid.NewGuid();
            var newAggregate = new LogicalDevice(
                newId,
                detachedSource.DeviceType,
                LogicalDevice.DetachedName(aggregate.FriendlyName),
                aggregate.RoomId,
                detachedSource,
                now,
                friendlyNameUserSet: aggregate.IsFriendlyNameUserSet);

            dbContext.LogicalDevices.Add(newAggregate);
            await CopyAccessRestrictionsAsync(logicalDeviceId, newId, now, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (modelRemovalRecorded) modelJobSignal.Pulse();

            await AnnounceSwitchAsync(aggregate, previousActiveSourceId);
            await NotifyChangedAsync(aggregate.Id, cancellationToken);
            await NotifyChangedAsync(newId, cancellationToken);

            return new DetachedLogicalDeviceDto(newId, logicalDeviceId);
        }
        catch (OnlySourceCannotBeDetachedDomainException ex)
        {
            throw new LogicalDeviceDetachRejectedException(logicalDeviceId, sourceId, ex.Message, ex);
        }
        catch (SourceNotFoundDomainException ex)
        {
            throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId, ex);
        }
    }

    private async Task CopyAccessRestrictionsAsync(Guid fromDeviceId, Guid toDeviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var overrides = await dbContext.DeviceAccessOverrides.AsNoTracking()
            .Where(row => row.LogicalDeviceId == fromDeviceId)
            .ToListAsync(cancellationToken);
        foreach (var row in overrides)
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(row.UserId, toDeviceId, row.Mode, now));

        var windows = await dbContext.DeviceAccessTimeWindows.AsNoTracking()
            .Where(row => row.LogicalDeviceId == fromDeviceId)
            .ToListAsync(cancellationToken);
        foreach (var row in windows)
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
                Guid.NewGuid(), row.UserId, toDeviceId, row.DayOfWeek, row.StartTime, row.EndTime));
    }

    public async Task PromotePrimaryAsync(Guid logicalDeviceId, Guid sourceId, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        try
        {
            var previousActiveSourceId = aggregate.ActiveSourceId;
            aggregate.PromotePrimary(sourceId, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
            await dbContext.SaveChangesAsync(cancellationToken);
            await AnnounceSwitchAsync(aggregate, previousActiveSourceId);
            await NotifyChangedAsync(aggregate.Id, cancellationToken);
        }
        catch (SourceNotFoundDomainException ex)
        {
            throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId, ex);
        }
    }

    public async Task SetFailoverPolicyAsync(Guid logicalDeviceId, ContractFailoverPolicy policy, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        var previousActiveSourceId = aggregate.ActiveSourceId;
        aggregate.SetFailoverPolicy((DomainFailoverPolicy)policy, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
        await dbContext.SaveChangesAsync(cancellationToken);
        await AnnounceSwitchAsync(aggregate, previousActiveSourceId);
        await NotifyChangedAsync(aggregate.Id, cancellationToken);
    }

    internal static string? PresentsAsRefusal(string deviceType, Reeve.Domain.Entities.BasicTilePresentation presentsAs)
    {
        var isSwitch = deviceType.Equals("Switch", StringComparison.OrdinalIgnoreCase);
        var isOutlet = deviceType.Equals("Outlet", StringComparison.OrdinalIgnoreCase);
        return presentsAs switch
        {
            Reeve.Domain.Entities.BasicTilePresentation.Light when !isSwitch && !isOutlet => "Only a switch or an outlet can be shown as a light.",
            Reeve.Domain.Entities.BasicTilePresentation.Outlet when !isSwitch => "Only a switch can be shown as an outlet.",
            _ => null,
        };
    }

    public async Task SetBasicTilePreferencesAsync(Guid logicalDeviceId, BasicTilePreferencesDto preferences, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        var domainPreferences = ToDomainBasicTilePreferences(logicalDeviceId, preferences);
        if (PresentsAsRefusal(aggregate.DeviceType, domainPreferences.PresentsAs) is { } refusal)
            throw new BasicTilePreferencesRejectedException(logicalDeviceId, refusal);
        var descriptor = DeviceProjection.DeserializeAvailabilityDescriptor(aggregate.CurrentState?.CapabilityDescriptorJson);
        var declaredKeys = DeclaredCapabilityKeys(descriptor);
        if (domainPreferences.QuickAction is not ("auto" or "none") && !declaredKeys.Contains(domainPreferences.QuickAction))
            throw new BasicTilePreferencesRejectedException(logicalDeviceId, "Quick action capability is not declared by this device.");
        if (domainPreferences.StateLine?.Any(key => !declaredKeys.Contains(key)) == true)
            throw new BasicTilePreferencesRejectedException(logicalDeviceId, "State line capability is not declared by this device.");

        aggregate.SetBasicTilePreferences(domainPreferences, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
        dbContext.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(
            Guid.NewGuid(), currentUserAccessor.UserId, "devices.basic_tile_preferences.updated", DevicesAuditEntityType,
            $"Basic tile preferences updated for device '{aggregate.Id}'.",
            System.Text.Json.JsonSerializer.Serialize(domainPreferences), clock.UtcNow));
        await dbContext.SaveChangesAsync(cancellationToken);
        await NotifyChangedAsync(aggregate.Id, cancellationToken);
    }

    private static BasicTilePreferences ToDomainBasicTilePreferences(Guid logicalDeviceId, BasicTilePreferencesDto preferences)
    {
        if (preferences is null) throw new BasicTilePreferencesRejectedException(logicalDeviceId, "Preferences are required.");
        if (preferences.StateLine is null) throw new BasicTilePreferencesRejectedException(logicalDeviceId, "State line is required.");
        try
        {
            return new BasicTilePreferences(preferences.QuickAction,
                preferences.StateLine.IsAuto ? null : preferences.StateLine.CapabilityKeys,
                (Reeve.Domain.Entities.BasicTileVisibility)preferences.Visibility,
                (Reeve.Domain.Entities.BasicTilePresentation)preferences.PresentsAs);
        }
        catch (ArgumentException exception)
        {
            throw new BasicTilePreferencesRejectedException(logicalDeviceId, exception.Message, exception);
        }
    }

    private static HashSet<string> DeclaredCapabilityKeys(Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor? descriptor)
    {
        var declaredKeys = new HashSet<string>(StringComparer.Ordinal);
        if (descriptor?.Capabilities is { } capabilities)
        {
            foreach (var capability in capabilities)
            {
                declaredKeys.Add(capability.Key);
                if (capability.Kind != Reeve.Contracts.Devices.Canonical.CapabilityKind.Channel
                    || capability.Key is not ("outlet.channels" or "switch.channels")) continue;
                foreach (var number in Reeve.Contracts.Devices.Canonical.DeclaredChannelNumbersHelper.GetDeclaredNumbers(capability) ?? new HashSet<int>())
                    declaredKeys.Add($"{capability.Key}[{number}].isOn");
            }
        }
        return declaredKeys;
    }

    public async Task SetAverageTemperatureExclusionAsync(Guid logicalDeviceId, bool exclude, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        if (exclude && !TemperatureReadings.AnyDeclared(aggregate.DeviceType, aggregate.Sources.Select(source =>
                DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson))))
        {
            throw new AverageTemperatureExclusionRejectedException(logicalDeviceId);
        }

        aggregate.SetExcludeFromAverageTemperature(exclude, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
        dbContext.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(
            Guid.NewGuid(), currentUserAccessor.UserId, "devices.average_temperature_exclusion.updated", DevicesAuditEntityType,
            $"Device '{aggregate.Id}' {(exclude ? "excluded from" : "included in")} the average temperature.",
            System.Text.Json.JsonSerializer.Serialize(new { exclude }), clock.UtcNow));
        await dbContext.SaveChangesAsync(cancellationToken);
        await NotifyChangedAsync(aggregate.Id, cancellationToken);
    }

    public async Task ReorderPrioritiesAsync(Guid logicalDeviceId, IReadOnlyList<Guid> orderedSourceIds, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        try
        {
            var previousActiveSourceId = aggregate.ActiveSourceId;
            aggregate.ReorderPriorities(orderedSourceIds, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
            await dbContext.SaveChangesAsync(cancellationToken);
            await AnnounceSwitchAsync(aggregate, previousActiveSourceId);
            await NotifyChangedAsync(aggregate.Id, cancellationToken);
        }
        catch (SourceNotFoundDomainException ex)
        {
            throw new InvalidLogicalDeviceOperationException(logicalDeviceId, "Reorder list contains a source id that does not belong to this logical device.", ex);
        }
        catch (InvalidLogicalDeviceOperationDomainException ex)
        {
            throw new InvalidLogicalDeviceOperationException(logicalDeviceId, ex.Message, ex);
        }
    }

    public async Task RenameAsync(Guid logicalDeviceId, string friendlyName, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        aggregate.Rename(friendlyName, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
        await dbContext.SaveChangesAsync(cancellationToken);
        await NotifyChangedAsync(aggregate.Id, cancellationToken);
    }

    public async Task AssignRoomAsync(Guid logicalDeviceId, Guid? roomId, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);

        if (roomId.HasValue && !await dbContext.Rooms.AnyAsync(r => r.Id == roomId.Value, cancellationToken))
        {
            throw new RoomNotFoundException(roomId.Value);
        }

        aggregate.AssignRoom(roomId, EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc));
        await dbContext.SaveChangesAsync(cancellationToken);
        await NotifyChangedAsync(aggregate.Id, cancellationToken);
    }

    public async Task RemoveAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default)
    {
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);
        LogicalDevice? removed = null;
        List<RemovedDeviceSource> removedSources = [];
        DeviceViewers? viewers = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            var sourceIds = await SourceIdsOfAsync(logicalDeviceId, cancellationToken);
            await modelGate.LockForModelChangeAsync(sourceIds, [logicalDeviceId], cancellationToken);
            await dbContext.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM core.logical_devices WHERE \"Id\" = {logicalDeviceId} FOR UPDATE", cancellationToken);
            var device = await dbContext.LogicalDevices.Include(row => row.Sources)
                .FirstOrDefaultAsync(row => row.Id == logicalDeviceId, cancellationToken);
            if (device is null) throw new LogicalDeviceNotFoundException(logicalDeviceId);
            var currentSourceIds = device.Sources.Select(source => source.Id).ToHashSet();
            if (!currentSourceIds.IsSubsetOf(sourceIds))
            {
                await transaction.RollbackAsync(cancellationToken);
                dbContext.ChangeTracker.Clear();
                continue;
            }
            removedSources = device.Sources.Select(source => new RemovedDeviceSource(source.PluginInstanceId, source.ExternalId)).ToList();
            viewers = viewerSnapshots.TryGetViewers(logicalDeviceId);
            await RemoveDeviceRowsAsync(device, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            removed = device;
            break;
        }
        if (removed is null) throw new InvalidOperationException($"Device {logicalDeviceId} kept gaining sources while its removal was locking.");

        sourceRemovals.Notify(removedSources, currentUserAccessor.UserId);

        await NotifyRemovedAsync(logicalDeviceId, viewers, cancellationToken);

        await deviceAlerts.SyncDevicesAsync([logicalDeviceId], cancellationToken);
    }

    private async Task RemoveDeviceRowsAsync(LogicalDevice device, CancellationToken cancellationToken)
    {
        var logicalDeviceId = device.Id;

        try
        {
            await LogicalDeviceRemoval.RemoveRowsAsync(dbContext, device, cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23503" })
        {
            throw new LogicalDeviceRemoveRejectedException(
                logicalDeviceId,
                "The device was not deleted: another record still refers to it. Remove that reference first.",
                ex);
        }
    }

    public async Task<RemovePhysicalDeviceResponse> RemoveSourceAsync(Guid sourceId, CancellationToken cancellationToken = default)
    {
        var logicalDeviceId = await dbContext.DeviceSources
            .Where(s => s.Id == sourceId)
            .Select(s => EF.Property<Guid>(s, LogicalDeviceIdProperty))
            .FirstOrDefaultAsync(cancellationToken);
        if (logicalDeviceId == Guid.Empty) throw new DeviceSourceNotFoundException(Guid.Empty, sourceId);

        await EnsureSourceVisibleAsync(logicalDeviceId, sourceId, cancellationToken);
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);

        bool logicalDeviceRemoved;
        RemovedDeviceSource removedSource;
        var modelRemovalRecorded = false;
        var activeSourceSwitched = false;
        DeviceViewers? viewers;

        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            await modelGate.LockForModelChangeAsync([sourceId], [logicalDeviceId], cancellationToken);
            await dbContext.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM core.logical_devices WHERE "Id" = {logicalDeviceId} FOR UPDATE""",
                cancellationToken);

            var aggregate = await dbContext.LogicalDevices
                .Include(d => d.Sources)
                    .ThenInclude(s => s.CurrentState)
                .FirstOrDefaultAsync(d => d.Id == logicalDeviceId, cancellationToken);
            if (aggregate is null || aggregate.Sources.All(s => s.Id != sourceId))
            {
                throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId);
            }

            var target = aggregate.Sources.First(s => s.Id == sourceId);
            removedSource = new RemovedDeviceSource(target.PluginInstanceId, target.ExternalId);
            viewers = viewerSnapshots.TryGetViewers(logicalDeviceId);

            if (aggregate.Sources.Count <= 1)
            {
                await RemoveDeviceRowsAsync(aggregate, cancellationToken);
                logicalDeviceRemoved = true;
            }
            else
            {
                var now = EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc);
                var previousActiveSourceId = aggregate.ActiveSourceId;
                var detached = aggregate.DetachSource(sourceId, now);
                activeSourceSwitched = ActiveSourceSelection.Switched(previousActiveSourceId, aggregate.ActiveSourceId);
                await modelGate.RecordSourceRemovedInTransactionAsync(logicalDeviceId, sourceId, cancellationToken);
                modelRemovalRecorded = true;
                dbContext.DeviceSources.Remove(detached);
                await dbContext.SaveChangesAsync(cancellationToken);
                logicalDeviceRemoved = false;
            }

            await transaction.CommitAsync(cancellationToken);
            sourceRemovals.Notify([removedSource], currentUserAccessor.UserId);
            if (modelRemovalRecorded) modelJobSignal.Pulse();
        }

        if (logicalDeviceRemoved)
        {
            await NotifyRemovedAsync(logicalDeviceId, viewers, cancellationToken);
            await NotifyPhysicalRemovedAsync(sourceId, logicalDeviceId, logicalDeviceRemoved: true, viewers, cancellationToken);
            await deviceAlerts.SyncDevicesAsync([logicalDeviceId], cancellationToken);
            return new RemovePhysicalDeviceResponse(sourceId, logicalDeviceId);
        }

        if (activeSourceSwitched) await switches.AnnounceAsync([logicalDeviceId]);
        await NotifyPhysicalRemovedAsync(sourceId, logicalDeviceId, logicalDeviceRemoved: false, viewers, cancellationToken);
        try
        {
            await NotifyChangedAsync(await GetDtoByIdAsync(logicalDeviceId, cancellationToken), cancellationToken);
        }
        catch (LogicalDeviceNotFoundException)
        {
        }

        return new RemovePhysicalDeviceResponse(sourceId, null);
    }

    public async Task RenameSourceAsync(Guid sourceId, string? friendlyName, CancellationToken cancellationToken = default)
    {
        var logicalDeviceId = await dbContext.DeviceSources
            .Where(s => s.Id == sourceId)
            .Select(s => EF.Property<Guid>(s, LogicalDeviceIdProperty))
            .FirstOrDefaultAsync(cancellationToken);
        if (logicalDeviceId == Guid.Empty) throw new DeviceSourceNotFoundException(Guid.Empty, sourceId);

        await EnsureSourceVisibleAsync(logicalDeviceId, sourceId, cancellationToken);
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);

        var aggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstAsync(d => d.Id == logicalDeviceId, cancellationToken);

        var now = EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc);
        aggregate.RenameSource(sourceId, friendlyName, now);
        dbContext.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(
            Guid.NewGuid(), currentUserAccessor.UserId, "devices.source.renamed", DevicesAuditEntityType,
            $"Physical device '{sourceId}' renamed.",
            System.Text.Json.JsonSerializer.Serialize(new { sourceId, friendlyName }), clock.UtcNow));
        await dbContext.SaveChangesAsync(cancellationToken);

        await NotifyChangedAsync(await GetDtoByIdAsync(logicalDeviceId, cancellationToken), cancellationToken);
    }

    public async Task RenameSourceChannelsAsync(Guid sourceId, IReadOnlyDictionary<string, string?> channelNames, CancellationToken cancellationToken = default)
    {
        if (channelNames.Count > MaxChannelRenamesPerRequest)
        {
            throw new ArgumentException($"At most {MaxChannelRenamesPerRequest} channel names can be set in one request.");
        }

        foreach (var (key, name) in channelNames)
        {
            if (!Household.HouseholdService.TryClassifyGangKey(key, out _, out _))
            {
                throw new ArgumentException($"'{key}' is not a channel key.");
            }

            if (name is not null && (name.Length > MaxChannelNameLength || name.Any(char.IsControl)))
            {
                throw new ArgumentException($"The name for '{key}' must be at most {MaxChannelNameLength} characters with no control characters.");
            }
        }

        var logicalDeviceId = await dbContext.DeviceSources
            .Where(s => s.Id == sourceId)
            .Select(s => EF.Property<Guid>(s, LogicalDeviceIdProperty))
            .FirstOrDefaultAsync(cancellationToken);
        if (logicalDeviceId == Guid.Empty) throw new DeviceSourceNotFoundException(Guid.Empty, sourceId);

        await EnsureSourceVisibleAsync(logicalDeviceId, sourceId, cancellationToken);
        await EnsureCanManageAsync(logicalDeviceId, cancellationToken);

        var aggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstAsync(d => d.Id == logicalDeviceId, cancellationToken);

        var source = aggregate.Sources.FirstOrDefault(s => s.Id == sourceId) ?? throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId);
        var declared = ChannelLabelOverrides.DeclaredChannels(DeviceProjection.DeserializeAvailabilityDescriptor(source.CurrentState?.CapabilityDescriptorJson));
        foreach (var (key, name) in channelNames)
        {
            if (!string.IsNullOrWhiteSpace(name)
                && Household.HouseholdService.TryClassifyGangKey(key, out var root, out var index)
                && !declared.Contains((root, index)))
            {
                throw new ArgumentException($"This device does not report a channel '{key}'.");
            }
        }

        var now = EnsureMonotonicTimestamp(clock.UtcNow, aggregate.UpdatedAtUtc);
        foreach (var (key, name) in channelNames)
        {
            aggregate.RenameSourceChannel(sourceId, key, name, now);
        }

        dbContext.AuditEntries.Add(new Reeve.Domain.Entities.AuditEntry(
            Guid.NewGuid(), currentUserAccessor.UserId, "devices.source.channels_renamed", DevicesAuditEntityType,
            $"Channel names of physical device '{sourceId}' updated.",
            System.Text.Json.JsonSerializer.Serialize(new { sourceId, channelNames }), clock.UtcNow));
        await dbContext.SaveChangesAsync(cancellationToken);
        await definitions.AnnounceAsync([logicalDeviceId], CancellationToken.None);

        await NotifyChangedAsync(await GetDtoByIdAsync(logicalDeviceId, cancellationToken), cancellationToken);
    }

    private const int MaxChannelNameLength = 200;
    private const int MaxChannelRenamesPerRequest = 64;

    private async Task NotifyPhysicalRemovedAsync(Guid sourceId, Guid logicalDeviceId, bool logicalDeviceRemoved,
        DeviceViewers? viewers, CancellationToken ct)
    {
        try
        {
            await notifier.NotifyPhysicalDeviceRemovedAsync(
                new PhysicalDeviceRemovedEvent(sourceId, logicalDeviceId, logicalDeviceRemoved), viewers, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send PhysicalDeviceRemoved notification for {DeviceSourceId}", sourceId);
        }
    }

    public async Task<Guid?> GetActiveSourceAsync(Guid logicalDeviceId, CancellationToken cancellationToken = default)
    {
        await EnsureCanViewAsync(logicalDeviceId, cancellationToken);
        var aggregate = await GetAggregateAsync(logicalDeviceId, cancellationToken);
        return aggregate.ActiveSourceId;
    }

    public async Task<IReadOnlyList<MergeSuggestionDto>> GetMergeSuggestionsAsync(CancellationToken cancellationToken = default)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue) return new List<MergeSuggestionDto>();

        var accessibleFilter = await authorizationService.GetAccessibleDevicesFilterAsync(userId.Value, cancellationToken);
        List<MergeSuggestion> suggestions;
        if (accessibleFilter is not null)
        {
            var accessibleIdsQuery = dbContext.LogicalDevices
                .Where(accessibleFilter)
                .Select(d => d.Id);

            suggestions = await dbContext.MergeSuggestions
                .AsNoTracking()
                .Where(s => !s.Dismissed && accessibleIdsQuery.Contains(s.LeftLogicalDeviceId) && accessibleIdsQuery.Contains(s.RightLogicalDeviceId))
                .ToListAsync(cancellationToken);
        }
        else
        {
            logger.LogWarning("Authorization service returned null accessible filter for user {UserId}; falling back to per-suggestion checks.", userId.Value);
            var allSuggestions = await dbContext.MergeSuggestions
                .AsNoTracking()
                .Where(s => !s.Dismissed)
                .ToListAsync(cancellationToken);

            suggestions = [];
            foreach (var suggestion in allSuggestions)
            {
                var leftAccess = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, suggestion.LeftLogicalDeviceId, cancellationToken);
                var rightAccess = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, suggestion.RightLogicalDeviceId, cancellationToken);
                if (leftAccess.CanView && rightAccess.CanView)
                {
                    suggestions.Add(suggestion);
                }
            }
        }

        if (currentUserAccessor.Principal is { } principal && suggestions.Count > 0)
        {
            var withinScope = await authorizationService.FilterDevicesWithinPatScopeAsync(
                principal,
                suggestions.SelectMany(s => new[] { s.LeftLogicalDeviceId, s.RightLogicalDeviceId }).Distinct().ToArray(),
                cancellationToken);
            suggestions = suggestions
                .Where(s => withinScope.Contains(s.LeftLogicalDeviceId) && withinScope.Contains(s.RightLogicalDeviceId))
                .ToList();
        }

        return suggestions
            .OrderByDescending(s => s.CreatedAtUtc)
            .Select(s => s.ToDto())
            .ToList();
    }

    public async Task DismissMergeSuggestionAsync(Guid suggestionId, CancellationToken cancellationToken = default)
    {
        var suggestion = await dbContext.MergeSuggestions.FirstOrDefaultAsync(s => s.Id == suggestionId, cancellationToken);
        if (suggestion == null) throw new MergeSuggestionNotFoundException(suggestionId);

        await EnsureCanControlAnyAsync(suggestionId, [suggestion.LeftLogicalDeviceId, suggestion.RightLogicalDeviceId], cancellationToken);

        suggestion.Dismiss(clock.UtcNow);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<LogicalDevice> GetAggregateAsync(Guid id, CancellationToken cancellationToken)
    {
        var aggregate = await dbContext.LogicalDevices
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

        if (aggregate == null) throw new LogicalDeviceNotFoundException(id);
        return aggregate;
    }

    private async Task NotifyChangedAsync(Guid id, CancellationToken ct)
    {
        try
        {
            await notifier.NotifyLogicalDeviceChangedAsync(new LogicalDeviceChangedEvent(id, await GetDtoByIdAsync(id, ct)), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send LogicalDeviceChanged notification for {LogicalDeviceId}", id);
        }
    }

    private async Task NotifyChangedAsync(LogicalDeviceDto dto, CancellationToken ct)
    {
        try
        {
            await notifier.NotifyLogicalDeviceChangedAsync(new LogicalDeviceChangedEvent(dto.Id, dto), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send LogicalDeviceChanged notification for {LogicalDeviceId}", dto.Id);
        }
    }

    private async Task NotifyRemovedAsync(Guid id, DeviceViewers? viewers, CancellationToken ct)
    {
        try
        {
            await notifier.NotifyLogicalDeviceRemovedAsync(new LogicalDeviceRemovedEvent(id), viewers, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send LogicalDeviceRemoved notification for {LogicalDeviceId}", id);
        }
    }

    private Task AnnounceMergedAsync(LogicalDevice target, Guid? previousActiveSourceId) =>
        ActiveSourceSelection.Switched(previousActiveSourceId, target.ActiveSourceId)
            ? switches.AnnounceAsync([target.Id])
            : definitions.AnnounceAsync([target.Id]);

    private Task AnnounceSwitchAsync(LogicalDevice device, Guid? previousActiveSourceId) =>
        ActiveSourceSelection.Switched(previousActiveSourceId, device.ActiveSourceId)
            ? switches.AnnounceAsync([device.Id])
            : Task.CompletedTask;

    private async Task EnsureCanViewAsync(Guid logicalDeviceId, CancellationToken ct)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue) throw new LogicalDeviceNotFoundException(logicalDeviceId);

        var access = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, logicalDeviceId, ct);
        if (!access.CanView) throw new LogicalDeviceNotFoundException(logicalDeviceId);

        var principal = currentUserAccessor.Principal;
        if (principal is not null)
        {
            var scopeOk = await authorizationService.IsDeviceWithinPatScopeAsync(principal, logicalDeviceId, ct);
            if (!scopeOk) throw new LogicalDeviceNotFoundException(logicalDeviceId);
        }
    }

    private async Task EnsureCanManageAsync(Guid logicalDeviceId, CancellationToken ct)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue) throw new LogicalDeviceForbiddenException(logicalDeviceId, Guid.Empty);

        var permissions = await authorizationService.GetPermissionCodesAsync(userId.Value, ct);
        if (!permissions.Contains(PermissionCodes.DevicesManage))
            throw new LogicalDeviceForbiddenException(logicalDeviceId, userId.Value);

        if (!(await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, logicalDeviceId, ct)).CanView)
            throw new LogicalDeviceNotFoundException(logicalDeviceId);

        var principal = currentUserAccessor.Principal;
        if (principal is not null)
        {
            var scopeOk = await authorizationService.IsDeviceWithinPatScopeAsync(principal, logicalDeviceId, ct);
            if (!scopeOk) throw new LogicalDeviceNotFoundException(logicalDeviceId);
        }
    }

    private async Task EnsureSourceVisibleAsync(Guid logicalDeviceId, Guid sourceId, CancellationToken ct)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue) throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId);

        var access = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, logicalDeviceId, ct);
        if (!access.CanView) throw new DeviceSourceNotFoundException(logicalDeviceId, sourceId);
    }

    private async Task EnsureCanControlAnyAsync(Guid contextId, IReadOnlyList<Guid> logicalDeviceIds, CancellationToken ct)
    {
        var userId = currentUserAccessor.UserId;
        if (!userId.HasValue) throw new LogicalDeviceForbiddenException(contextId, Guid.Empty);

        var principal = currentUserAccessor.Principal;
        foreach (var id in logicalDeviceIds)
        {
            var access = await authorizationService.GetEffectiveDeviceAccessAsync(userId.Value, id, ct);
            if (!access.CanControl) continue;

            if (principal is not null)
            {
                var scopeOk = await authorizationService.IsDeviceWithinPatScopeAsync(principal, id, ct);
                if (!scopeOk) continue;
            }

            return;
        }

        throw new LogicalDeviceForbiddenException(contextId, userId.Value);
    }

    private async Task<LogicalDeviceDto> GetDtoByIdAsync(Guid id, CancellationToken cancellationToken)
    {
        var unwritten = liveStates.Unwritten();
        var aggregate = await dbContext.LogicalDevices
            .AsNoTracking()
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);

        if (aggregate == null) throw new LogicalDeviceNotFoundException(id);
        return aggregate.ToDto(clock.UtcNow, freshness, unwritten);
    }

    private static DateTimeOffset EnsureMonotonicTimestamp(DateTimeOffset candidate, params DateTimeOffset[] lowerBounds)
    {
        var result = candidate;
        foreach (var lowerBound in lowerBounds)
        {
            if (lowerBound > result)
            {
                result = lowerBound;
            }
        }
        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Merge of {SourceDeviceId} into {TargetDeviceId} dropped action {ActionId} for '{CapabilityKey}' in scene {SceneId}: the target already has one.")]
    private static partial void LogMergeDroppedAction(
        ILogger logger,
        Guid sourceDeviceId,
        Guid targetDeviceId,
        Guid actionId,
        string capabilityKey,
        Guid sceneId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Merge of {SourceDeviceId} into {TargetDeviceId} deleted helpers {HelperNames} with the merged-away device: the target already has helpers of those names.")]
    private static partial void LogMergeDeletedHelpers(ILogger logger, Guid sourceDeviceId, Guid targetDeviceId, string helperNames);
}
