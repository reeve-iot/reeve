using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Automations;

public sealed partial class AutomationTriggerMatchGate(
    IServiceScopeFactory scopeFactory,
    TriggerStateConditionRegistry conditions,
    IRemovedDeviceRunCheck removedDevices,
    IWorkflowOwnerDeviceView ownerDeviceView,
    ILogger<AutomationTriggerMatchGate> logger)
{
    public Task<OwnerDeviceAnswer> OwnerMayViewFiringDeviceAsync(Guid workflowId, Guid deviceId) =>
        ownerDeviceView.OwnerMayViewAsync(workflowId, deviceId);

    public async Task<AutomationRunParameters?> AdmitRunAsync(
        Guid automationId,
        Guid firingTriggerId,
        ArmedTriggerIdentity armedWith,
        AutomationRunParameters lastKnown,
        CancellationToken cancellationToken)
    {
        AutomationMatchSubject? subject;
        try
        {
            subject = await LoadAsync(automationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not read the trigger match mode for automation {AutomationId}; the run starts as if the mode were Any.",
                automationId);
            return lastKnown;
        }

        return await DecideAsync(subject, automationId, firingTriggerId, armedWith, cancellationToken).ConfigureAwait(false);
    }

    internal Task<AutomationRunParameters?> AdmitRunAsync(
        AutomationFire fire, AutomationMatchSubject? subject, CancellationToken cancellationToken) =>
        DecideAsync(
            subject, fire.AutomationId, fire.TriggerId, new ArmedTriggerIdentity(fire.TriggerTypeId, fire.ConfigurationJson), cancellationToken);

    private async Task<AutomationRunParameters?> DecideAsync(
        AutomationMatchSubject? subject,
        Guid automationId,
        Guid firingTriggerId,
        ArmedTriggerIdentity armedWith,
        CancellationToken cancellationToken)
    {
        var firing = subject?.Triggers.FirstOrDefault(trigger => trigger.Id == firingTriggerId);
        if (subject is not { AutomationEnabled: true } || firing is not { IsEnabled: true })
        {
            LogTriggerDisabledOrDeleted(logger, automationId, firingTriggerId);
            return null;
        }

        if (firing.Identity != armedWith)
        {
            LogTriggerConfigurationChanged(logger, automationId, firingTriggerId);
            return null;
        }

        if (await StoppedForRemovedDeviceAsync(automationId, cancellationToken).ConfigureAwait(false))
        {
            LogStoppedForRemovedDevice(logger, automationId);
            return null;
        }

        if (subject.MatchMode == AutomationTriggerMatchMode.Any)
        {
            return subject.RunParameters;
        }

        var siblings = subject.Triggers.Where(trigger => trigger.IsEnabled && trigger.Id != firingTriggerId).ToList();
        var unseen = await SiblingsOnDevicesTheOwnerMayNotViewAsync(subject.WorkflowId, siblings, cancellationToken).ConfigureAwait(false);
        foreach (var sibling in siblings)
        {
            var (satisfied, reason) = unseen.TryGetValue(sibling.Id, out var unseenReason)
                ? (false, unseenReason)
                : await EvaluateAsync(sibling, cancellationToken).ConfigureAwait(false);
            if (satisfied)
            {
                continue;
            }

            LogSiblingBlocksRun(logger, automationId, firingTriggerId, sibling.Id, sibling.TriggerTypeId, reason);

            return null;
        }

        return subject.RunParameters;
    }

    public async Task<bool> AllowsWakeAsync(
        Guid firingTriggerId,
        ArmedTriggerIdentity armedWith,
        CancellationToken cancellationToken)
    {
        WakeSubject? subject;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            subject = await db.AutomationTriggers
                .AsNoTracking()
                .Where(trigger => trigger.Id == firingTriggerId)
                .Select(trigger => new WakeSubject(
                    trigger.IsEnabled && trigger.Automation.IsEnabled, trigger.TriggerTypeId, trigger.ConfigurationJson))
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read trigger {TriggerId}; its fire wakes the runs parked on it.", firingTriggerId);
            return true;
        }

        if (subject is { Enabled: true } && new ArmedTriggerIdentity(subject.TriggerTypeId, subject.ConfigurationJson) == armedWith)
        {
            return true;
        }

        LogFireWokeNoParkedRun(logger, firingTriggerId);
        return false;
    }

    private async Task<IReadOnlyDictionary<Guid, string>> SiblingsOnDevicesTheOwnerMayNotViewAsync(
        Guid workflowId,
        IReadOnlyCollection<AutomationTriggerRow> siblings,
        CancellationToken cancellationToken)
    {
        var onDevices = siblings
            .Where(sibling => BuiltInTriggerTypes.IsDeviceBound(sibling.TriggerTypeId))
            .Select(sibling => (sibling.Id, Device: TriggerDeviceReference.Read(sibling.ConfigurationJson)))
            .Where(sibling => sibling.Device is not null)
            .Select(sibling => (sibling.Id, Device: sibling.Device!.Value))
            .ToList();
        if (onDevices.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        IReadOnlySet<Guid> visible;
        try
        {
            visible = await ownerDeviceView
                .DevicesOwnerMayViewAsync(workflowId, onDevices.Select(sibling => sibling.Device).Distinct().ToArray(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not read whether the owner of workflow {WorkflowId} may view the devices of its all-match triggers; "
                + "those triggers count as not satisfied.",
                workflowId);
            return onDevices.ToDictionary(sibling => sibling.Id, _ => "could not be checked against the workflow owner's device access");
        }

        return onDevices
            .Where(sibling => !visible.Contains(sibling.Device))
            .ToDictionary(sibling => sibling.Id, _ => "is on a device the workflow's owner may not view");
    }

    private async Task<(bool Satisfied, string Reason)> EvaluateAsync(
        AutomationTriggerRow sibling,
        CancellationToken cancellationToken)
    {
        var condition = conditions.Find(sibling.TriggerTypeId);
        if (condition is null)
        {
            return (false, "is an event, so it has no state to be satisfied by");
        }

        try
        {
            var config = TriggerConfiguration.Parse(sibling.ConfigurationJson);
            var satisfied = await condition.IsSatisfiedAsync(config, cancellationToken).ConfigureAwait(false);
            return satisfied switch
            {
                true => (true, string.Empty),
                false => (false, "is not satisfied"),
                _ => (false, "could not be evaluated"),
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Evaluating trigger {TriggerId} as a condition failed.", sibling.Id);
            return (false, "could not be evaluated");
        }
    }

    private async Task<bool> StoppedForRemovedDeviceAsync(Guid automationId, CancellationToken cancellationToken)
    {
        try
        {
            return await removedDevices.StoppedForRemovedDeviceAsync(automationId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not check automation {AutomationId} for removed devices; the run starts.", automationId);
            return false;
        }
    }

    internal async Task<AutomationMatchSubject?> LoadAsync(Guid automationId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        return await db.Automations
            .AsNoTracking()
            .Where(automation => automation.Id == automationId)
            .Select(automation => new AutomationMatchSubject(
                automation.IsEnabled,
                automation.WorkflowId,
                automation.InputParametersJson,
                automation.IsDebugMode,
                automation.TriggerMatchMode,
                automation.CreatedByUserId,
                automation.Triggers
                    .Select(trigger => new AutomationTriggerRow(
                        trigger.Id, trigger.IsEnabled, trigger.TriggerTypeId, trigger.ConfigurationJson))
                    .ToList()))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    private sealed record WakeSubject(bool Enabled, string TriggerTypeId, string ConfigurationJson);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: it or its trigger {FiringTriggerId} was disabled or deleted after the trigger fired.")]
    private static partial void LogTriggerDisabledOrDeleted(ILogger logger, Guid automationId, Guid firingTriggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: trigger {FiringTriggerId} fired under a type or configuration it no longer has; it is re-armed with the current one.")]
    private static partial void LogTriggerConfigurationChanged(ILogger logger, Guid automationId, Guid firingTriggerId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: it uses a device that was removed, so it was stopped.")]
    private static partial void LogStoppedForRemovedDevice(ILogger logger, Guid automationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Automation {AutomationId} did not run: trigger {FiringTriggerId} fired, but its all-match sibling {SiblingTriggerId} ({SiblingTriggerTypeId}) {Reason}.")]
    private static partial void LogSiblingBlocksRun(
        ILogger logger,
        Guid automationId,
        Guid firingTriggerId,
        Guid siblingTriggerId,
        string siblingTriggerTypeId,
        string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Trigger {TriggerId} fired under a type or configuration it no longer has, or was disabled or deleted; its fire woke no parked run.")]
    private static partial void LogFireWokeNoParkedRun(ILogger logger, Guid triggerId);
}
