using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Api.Contracts.Changes;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Devices.Grains;

using DomainFailoverPolicy = Reeve.Domain.Entities.FailoverPolicy;
using DomainSourceHealth = Reeve.Domain.Entities.SourceHealth;
using DataChange = Reeve.Infrastructure.Changes.Change;

namespace Reeve.Infrastructure.Devices;

public interface IPluginInstanceOutage
{
    Task RecordAsync(Guid instanceId, CancellationToken cancellationToken);

    Task RecordIfDisabledAsync(Guid instanceId, CancellationToken cancellationToken);

    Task LiftAsync(Guid instanceId, CancellationToken cancellationToken);

    Task LiftAsync(Guid instanceId, IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> RecordSessionAbsentAsync(Guid instanceId, DateTimeOffset readAtUtc, CancellationToken cancellationToken);

    Task LiftSeenSinceAsync(Guid instanceId, DateTimeOffset connectedAtUtc, CancellationToken cancellationToken);
}

public sealed partial class PluginInstanceOutage(
    ReeveDbContext dbContext,
    IDeviceModelGate modelGate,
    ISystemClock clock,
    ILogicalDeviceRealtimeNotifier notifier,
    IDeviceRealtimeNotifier availabilityNotifier,
    IOptions<AutomationFreshnessOptions> freshnessOptions,
    ILiveDeviceStates liveStates,
    IActiveSourceSwitches switches,
    ILogger<PluginInstanceOutage> logger) : IPluginInstanceOutage
{
    public Task RecordAsync(Guid instanceId, CancellationToken cancellationToken) =>
        ApplyAsync(instanceId, Change.Down, requireDisabled: false, seenBefore: null, seenSince: null, only: null, cancellationToken);

    public Task RecordIfDisabledAsync(Guid instanceId, CancellationToken cancellationToken) =>
        ApplyAsync(instanceId, Change.Down, requireDisabled: true, seenBefore: null, seenSince: null, only: null, cancellationToken);

    public Task LiftAsync(Guid instanceId, CancellationToken cancellationToken) =>
        ApplyAsync(instanceId, Change.Up, requireDisabled: false, seenBefore: null, seenSince: null, only: null, cancellationToken);

    public Task LiftAsync(Guid instanceId, IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken) =>
        sourceIds.Count == 0
            ? Task.CompletedTask
            : ApplyAsync(instanceId, Change.Up, requireDisabled: false, seenBefore: null, seenSince: null, only: sourceIds, cancellationToken);

    public Task<IReadOnlyList<Guid>> RecordSessionAbsentAsync(Guid instanceId, DateTimeOffset readAtUtc, CancellationToken cancellationToken) =>
        ApplyAsync(instanceId, Change.SessionAbsent, requireDisabled: false, seenBefore: readAtUtc, seenSince: null, only: null, cancellationToken);

    public Task LiftSeenSinceAsync(Guid instanceId, DateTimeOffset connectedAtUtc, CancellationToken cancellationToken) =>
        ApplyAsync(instanceId, Change.Up, requireDisabled: false, seenBefore: null, seenSince: connectedAtUtc, only: null, cancellationToken);

    private enum Change { Down, Up, SessionAbsent }

    private static Expression<Func<DeviceSource, bool>> AffectedBy(Guid instanceId, bool record) => record
        ? s => s.PluginInstanceId == instanceId && s.Health != DomainSourceHealth.Offline
        : s => s.PluginInstanceId == instanceId && s.OfflineByHost;

    private static Expression<Func<DeviceSource, bool>> NotSeenSince(DateTimeOffset? seenBefore) =>
        seenBefore is { } bound ? s => s.LastSeenAtUtc < bound : s => true;

    private static Expression<Func<DeviceSource, bool>> SeenInSession(DateTimeOffset? seenSince) =>
        seenSince is { } since ? s => s.LastSeenAtUtc >= since : s => true;

    private static Expression<Func<DeviceSource, bool>> Listed(IReadOnlyCollection<Guid>? only) =>
        only is not null ? s => only.Contains(s.Id) : s => true;

    private async Task<IReadOnlyList<Guid>> ApplyAsync(
        Guid instanceId, Change change, bool requireDisabled, DateTimeOffset? seenBefore, DateTimeOffset? seenSince,
        IReadOnlyCollection<Guid>? only, CancellationToken cancellationToken)
    {
        var record = change != Change.Up;
        var affected = AffectedBy(instanceId, record);
        var notSeenSince = NotSeenSince(seenBefore);
        var seenInSession = SeenInSession(seenSince);
        var listed = Listed(only);
        var health = record ? DomainSourceHealth.Offline : DomainSourceHealth.Online;
        var now = clock.UtcNow;

        List<Guid> deviceIds;
        List<Guid> changedSourceIds;
        List<Guid> switchedDeviceIds;
        await using (var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            var candidates = dbContext.DeviceSources.Where(affected).Where(notSeenSince).Where(seenInSession).Where(listed)
                .Where(s => !requireDisabled || dbContext.PluginInstances.Any(i => i.Id == instanceId && !i.IsEnabled));
            var sourceIds = await candidates.Select(s => s.Id).ToListAsync(cancellationToken);
            if (sourceIds.Count == 0)
                return [];
            await modelGate.LockForModelChangeAsync(sourceIds, [], cancellationToken);
            deviceIds = await dbContext.DeviceSources
                .Where(s => sourceIds.Contains(s.Id) && EF.Property<Guid?>(s, "LogicalDeviceId") != null)
                .Select(s => EF.Property<Guid>(s, "LogicalDeviceId")).Distinct().ToListAsync(cancellationToken);

            var elections = await ReadElectionsAsync(deviceIds, cancellationToken);
            var named = ChangeSet.Of(
            [
                .. sourceIds.Select(id => new DataChange(ChangeKind.DeviceSource, id)),
                .. deviceIds.Select(id => new DataChange(ChangeKind.Device, id)),
            ]);
            var updated = await dbContext.WritingAsync(named, () => candidates
                .Where(s => sourceIds.Contains(s.Id))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(p => p.Health, health)
                    .SetProperty(p => p.OfflineByHost, record), cancellationToken));
            if (updated == 0)
                return [];
            changedSourceIds = updated == sourceIds.Count || change != Change.SessionAbsent
                ? sourceIds
                : await dbContext.DeviceSources
                    .Where(s => sourceIds.Contains(s.Id) && s.OfflineByHost == record && s.Health == health)
                    .Select(s => s.Id).ToListAsync(cancellationToken);
            await dbContext.LogicalDevices
                .Where(d => deviceIds.Contains(d.Id) && d.UpdatedAtUtc < now)
                .ExecuteUpdateAsync(d => d.SetProperty(p => p.UpdatedAtUtc, now), cancellationToken);
            switchedDeviceIds = await ElectAgainAsync(elections, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        switch (change)
        {
            case Change.Down:
                LogInstanceDownSourcesOffline(logger, instanceId, deviceIds.Count);
                break;
            case Change.SessionAbsent:
                LogAdapterSessionAbsentSourcesOffline(logger, instanceId, deviceIds.Count);
                break;
            default:
                LogInstanceRunningSourcesOnline(logger, instanceId, deviceIds.Count);
                break;
        }
        await switches.AnnounceAsync(switchedDeviceIds);
        await NotifyAsync(deviceIds, now, cancellationToken);
        return changedSourceIds;
    }

    private Task<List<Election>> ReadElectionsAsync(List<Guid> deviceIds, CancellationToken cancellationToken) =>
        dbContext.LogicalDevices.AsNoTracking()
            .Where(device => deviceIds.Contains(device.Id))
            .Select(device => new Election(
                device.Id,
                device.FailoverPolicy,
                device.LastActiveSourceId,
                device.Sources.Select(source => new Candidate(source.Id, source.Health, source.Priority)).ToList()))
            .ToListAsync(cancellationToken);

    private async Task<List<Guid>> ElectAgainAsync(List<Election> before, CancellationToken cancellationToken)
    {
        var after = (await ReadElectionsAsync([.. before.Select(election => election.DeviceId)], cancellationToken))
            .ToDictionary(election => election.DeviceId);
        var switched = new List<Guid>();
        foreach (var election in before)
        {
            if (!after.TryGetValue(election.DeviceId, out var current))
            {
                continue;
            }

            var activeBefore = election.Winner(election.LastActiveSourceId);
            var active = current.Winner(activeBefore);
            if (current.Sources.Count > 1 && active != current.LastActiveSourceId)
            {
                await dbContext.WritingAsync(
                    ChangeSet.Of(new DataChange(ChangeKind.Device, current.DeviceId)),
                    () => dbContext.LogicalDevices.Where(device => device.Id == current.DeviceId)
                        .ExecuteUpdateAsync(set => set.SetProperty(device => device.LastActiveSourceId, active), cancellationToken));
            }

            if (ActiveSourceSelection.Switched(activeBefore, active))
            {
                switched.Add(current.DeviceId);
            }
        }

        return switched;
    }

    private sealed record Candidate(Guid Id, DomainSourceHealth Health, int Priority) : IFailoverCandidate;

    private sealed record Election(
        Guid DeviceId, DomainFailoverPolicy FailoverPolicy, Guid? LastActiveSourceId, List<Candidate> Sources)
    {
        public Guid? Winner(Guid? lastActiveSourceId) =>
            ActiveSourceSelection.Select(Sources, FailoverPolicy, lastActiveSourceId);
    }

    private async Task NotifyAsync(List<Guid> deviceIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var unwritten = liveStates.Unwritten();
        var devices = await dbContext.LogicalDevices.AsNoTracking()
            .Include(d => d.Sources)
                .ThenInclude(s => s.CurrentState)
            .AsSplitQuery()
            .Where(d => deviceIds.Contains(d.Id))
            .ToListAsync(cancellationToken);
        foreach (var device in devices)
        {
            try
            {
                await notifier.NotifyLogicalDeviceChangedAsync(
                    new LogicalDeviceChangedEvent(device.Id, device.ToDto(now, freshnessOptions.Value, unwritten)), cancellationToken);
                await availabilityNotifier.NotifyDeviceAvailabilityChangedAsync(
                    new DeviceAvailabilityChangedEvent(device.Id, device.Availability.ToString(), device.UpdatedAtUtc), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to send the outage notification for logical device {LogicalDeviceId}.", device.Id);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} is down: the sources of {DeviceCount} devices are recorded Offline.")]
    private static partial void LogInstanceDownSourcesOffline(ILogger logger, Guid instanceId, int deviceCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "The adapter session of plugin instance {InstanceId} is absent: the sources of {DeviceCount} devices are recorded Offline.")]
    private static partial void LogAdapterSessionAbsentSourcesOffline(ILogger logger, Guid instanceId, int deviceCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} is running: the sources of {DeviceCount} devices it held Offline are Online again.")]
    private static partial void LogInstanceRunningSourcesOnline(ILogger logger, Guid instanceId, int deviceCount);
}
