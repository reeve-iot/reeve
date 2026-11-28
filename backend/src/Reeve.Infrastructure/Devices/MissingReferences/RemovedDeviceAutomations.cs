using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed record RemovedDevice(Guid Id, string? Name);

public sealed record RemovedDeviceStopOutcome(IReadOnlyList<DisabledAutomation> Disabled, IReadOnlySet<Guid> Stopped);

public sealed class RemovedDeviceAutomations(
    ReeveDbContext db,
    WorkflowDbContext workflowDb,
    IDeviceModelAlerts alerts,
    ISystemClock clock)
{
    public async Task<RemovedDeviceStopOutcome> StopAsync(IReadOnlyCollection<Guid>? automationIds,
        IReadOnlyDictionary<Guid, string> removedNames, CancellationToken cancellationToken)
    {
        var query = db.Automations.AsNoTracking().Include(automation => automation.Triggers)
            .Where(automation => automation.IsEnabled || automation.DisabledReason == AutomationDisabledReasons.DeviceModel
                || automation.DisabledReason == AutomationDisabledReasons.DeviceRemoved);
        if (automationIds is not null) query = query.Where(automation => automationIds.Contains(automation.Id));
        var candidates = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        var stopped = candidates.Where(automation => automation.DisabledReason == AutomationDisabledReasons.DeviceRemoved)
            .Select(automation => automation.Id).ToHashSet();
        var running = candidates.Where(automation => !stopped.Contains(automation.Id)).ToList();
        var seen = await DeviceMissesAsync(db, workflowDb, running, cancellationToken).ConfigureAwait(false);
        var broken = running.Where(automation => RemovedDeviceStopPlan.Blocking(automation, seen[automation.Id]).Count > 0)
            .Select(automation => automation.Id).ToArray();
        if (broken.Length == 0) return new RemovedDeviceStopOutcome([], stopped);

        IReadOnlyList<DisabledAutomation> disabled;
        await using (var write = await AutomationRowWrite.BeginAsync(db, broken, cancellationToken).ConfigureAwait(false))
        {
            var locked = await db.Automations.Include(automation => automation.Triggers).Where(automation => broken.Contains(automation.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var misses = await DeviceMissesAsync(db, workflowDb, locked, cancellationToken).ConfigureAwait(false);
            disabled = RemovedDeviceStopPlan.Stop(locked, misses, removedNames, clock.UtcNow);
            stopped.UnionWith(locked.Where(automation => automation.DisabledReason == AutomationDisabledReasons.DeviceRemoved)
                .Select(automation => automation.Id));
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await alerts.AutomationsDisabledAsync(disabled, AutomationDisabledReasons.DeviceRemoved, null, cancellationToken).ConfigureAwait(false);
        return new RemovedDeviceStopOutcome(disabled, stopped);
    }

    public static async Task<IReadOnlyList<ResumedAutomation>> ResumeAsync(ReeveDbContext db, WorkflowDbContext workflowDb,
        IReadOnlyCollection<Guid> automationIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stopped = await db.Automations.AsNoTracking()
            .Where(automation => automationIds.Contains(automation.Id) && automation.DisabledReason == AutomationDisabledReasons.DeviceRemoved)
            .Select(automation => automation.Id).ToArrayAsync(cancellationToken).ConfigureAwait(false);
        if (stopped.Length == 0) return [];

        await using var write = await AutomationRowWrite.BeginAsync(db, stopped, cancellationToken).ConfigureAwait(false);
        var locked = await db.Automations.Include(automation => automation.Triggers).Where(automation => stopped.Contains(automation.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var resumed = RemovedDeviceStopPlan.Resume(locked, await DeviceMissesAsync(db, workflowDb, locked, cancellationToken).ConfigureAwait(false), now);
        foreach (var automation in resumed)
            db.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), null, "automation.resumed", "Automation", $"automation.resumed on Automation ({automation.Id})",
                JsonSerializer.Serialize(new { Reason = AutomationDisabledReasons.DeviceRemoved }), now));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
        return resumed;
    }

    private static async Task<ILookup<Guid, MissingReference>> DeviceMissesAsync(ReeveDbContext db, WorkflowDbContext workflowDb,
        IReadOnlyCollection<Automation> automations, CancellationToken cancellationToken) =>
        (await MissingReferenceReader.ForAutomationsAsync(db, workflowDb, automations, cancellationToken).ConfigureAwait(false))
        .SelectMany(group => group).Where(miss => miss.Kind == MissingReferenceKind.Device).ToLookup(miss => miss.ObjectId);
}

internal static class RemovedDeviceStopPlan
{
    private const string TriggerPrefix = "trigger:";

    public static IReadOnlyList<MissingReference> Blocking(Automation automation, IEnumerable<MissingReference> deviceMisses) =>
        Blocking(automation.TriggerMatchMode, automation.Triggers.Where(trigger => trigger.IsEnabled).Select(trigger => trigger.Id), deviceMisses);

    public static IReadOnlyList<MissingReference> Blocking(AutomationTriggerMatchMode matchMode, IEnumerable<Guid> enabledTriggerIds,
        IEnumerable<MissingReference> deviceMisses)
    {
        var misses = deviceMisses.ToList();
        var inRun = misses.Where(miss => !miss.Location.StartsWith(TriggerPrefix, StringComparison.Ordinal)).ToList();
        var armable = enabledTriggerIds.Select(id => $"{TriggerPrefix}{id}").ToHashSet();
        var deadTriggers = misses.Where(miss => armable.Contains(miss.Location)).ToList();
        var dead = deadTriggers.Select(miss => miss.Location).ToHashSet();
        var neverFires = dead.Count > 0 && (matchMode == AutomationTriggerMatchMode.All || dead.SetEquals(armable));
        return neverFires ? [.. inRun, .. deadTriggers] : inRun;
    }

    public static IReadOnlyList<DisabledAutomation> Stop(IEnumerable<Automation> automations, ILookup<Guid, MissingReference> misses,
        IReadOnlyDictionary<Guid, string> removedNames, DateTimeOffset now)
    {
        var disabled = new List<DisabledAutomation>();
        foreach (var automation in automations)
        {
            var blocking = Blocking(automation, misses[automation.Id]);
            if (blocking.Count == 0) continue;
            var detail = Detail(blocking.Select(miss => miss.TargetId), removedNames);
            if (automation.DisableForRemovedDevice(now, detail)) disabled.Add(new DisabledAutomation(automation.Id, automation.Name, detail));
        }
        return disabled;
    }

    public static IReadOnlyList<ResumedAutomation> Resume(IEnumerable<Automation> automations, ILookup<Guid, MissingReference> misses, DateTimeOffset now) =>
        automations.Where(automation => Blocking(automation, misses[automation.Id]).Count == 0 && automation.ResumeAfterDeviceRemoval(now))
            .Select(automation => new ResumedAutomation(automation.Id, automation.Name, now)).ToArray();

    public static string Detail(IEnumerable<Guid> deviceIds, IReadOnlyDictionary<Guid, string> removedNames)
    {
        var ids = deviceIds.Distinct().OrderBy(id => removedNames.ContainsKey(id) ? 0 : 1).ThenBy(id => id).ToArray();
        var first = removedNames.TryGetValue(ids[0], out var name) && !string.IsNullOrWhiteSpace(name) ? $"'{name}'" : ids[0].ToString("D");
        return ids.Length == 1 ? $"Device {first} was removed." : $"Device {first} and {ids.Length - 1} more were removed.";
    }
}

public interface IRemovedDeviceRunCheck
{
    Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken);
}

public sealed class RemovedDeviceRunCheck(IServiceScopeFactory scopeFactory, RemovedDeviceSignal signal, ISystemClock clock) : IRemovedDeviceRunCheck
{
    private readonly CleanRunMemo clean = new();

    public async Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken)
    {
        var epoch = signal.Epoch;
        var now = clock.UtcNow;
        if (clean.IsClean(automationId, epoch, now)) return false;
        await using var scope = scopeFactory.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<RemovedDeviceAutomations>()
            .StopAsync([automationId], new Dictionary<Guid, string>(), cancellationToken).ConfigureAwait(false);
        var stopped = outcome.Stopped.Contains(automationId);
        clean.Record(automationId, epoch, now, stopped);
        return stopped;
    }
}

internal sealed class CleanRunMemo
{
    internal static readonly TimeSpan CleanFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, (long Epoch, DateTimeOffset At)> clean = new();

    public bool IsClean(Guid automationId, long removalEpoch, DateTimeOffset now) =>
        clean.TryGetValue(automationId, out var seen) && seen.Epoch == removalEpoch && now - seen.At < CleanFor;

    public void Record(Guid automationId, long removalEpoch, DateTimeOffset now, bool stopped)
    {
        if (stopped) clean.TryRemove(automationId, out _);
        else clean[automationId] = (removalEpoch, now);
    }
}
