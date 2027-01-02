using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class AutomationInputReferenceSource(ReeveDbContext db, WorkflowDbContext workflowDb) : IDeviceReferenceSource
{
    private sealed record BoundAutomation(Guid Id, Guid WorkflowId, string? InputParametersJson);

    public string ObjectType => "automation";

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var pattern = $"%{deviceId:D}%";
        var workflowIds = (await CurrentWorkflowVersions.MentioningWithCallersAsync(workflowDb, deviceId, cancellationToken)).Select(view => view.WorkflowId).ToArray();
        var automations = await db.Automations.AsNoTracking()
            .Where(automation => (automation.InputParametersJson != null && EF.Functions.ILike(automation.InputParametersJson, pattern))
                || (automation.InputParametersJson != null && workflowIds.Contains(automation.WorkflowId)))
            .Select(automation => new BoundAutomation(automation.Id, automation.WorkflowId, automation.InputParametersJson)).ToListAsync(cancellationToken);
        return (await ReadAsync(automations, cancellationToken)).Where(reference => reference.DeviceId == deviceId).ToArray();
    }

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var automations = await db.Automations.AsNoTracking().Where(automation => objectIds.Contains(automation.Id))
            .Select(automation => new BoundAutomation(automation.Id, automation.WorkflowId, automation.InputParametersJson)).ToListAsync(cancellationToken);
        return await ReadAsync(automations, cancellationToken);
    }

    internal Task<IReadOnlyList<DeviceReference>> ReadForAsync(Automation automation, CancellationToken cancellationToken) =>
        ReadAsync([new BoundAutomation(automation.Id, automation.WorkflowId, automation.InputParametersJson)], cancellationToken);

    public async Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken)
    {
        var callers = await CurrentWorkflowVersions.CallersOfAsync(workflowDb, calleeWorkflowId, cancellationToken);
        if (callers.Count == 0) return [];
        return await db.Automations.AsNoTracking().Where(automation => callers.Contains(automation.WorkflowId)).Select(automation => automation.Id).ToListAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<DeviceReference>> ReadAsync(IReadOnlyList<BoundAutomation> automations, CancellationToken cancellationToken)
    {
        if (automations.Count == 0) return [];
        var workflowIds = automations.Select(automation => automation.WorkflowId).Distinct().ToArray();
        var currentVersionIds = await workflowDb.Workflows.AsNoTracking().Where(workflow => workflowIds.Contains(workflow.Id) && workflow.CurrentVersionId != null)
            .Select(workflow => new { workflow.Id, VersionId = workflow.CurrentVersionId!.Value }).ToListAsync(cancellationToken);
        var versionIds = currentVersionIds.Select(item => item.VersionId).ToArray();
        var versions = (await workflowDb.WorkflowVersions.AsNoTracking().Where(version => versionIds.Contains(version.Id))
            .Select(version => new { version.Id, version.InputParametersJson, version.DefinitionJson }).ToListAsync(cancellationToken))
            .ToDictionary(version => version.Id);

        var bound = new List<(BoundAutomation Automation, string? Parameters, string? Definition)>();
        foreach (var automation in automations)
        {
            var current = currentVersionIds.FirstOrDefault(item => item.Id == automation.WorkflowId);
            if (current is null || !versions.TryGetValue(current.VersionId, out var version)) continue;
            bound.Add((automation, version.InputParametersJson, version.DefinitionJson));
        }

        if (bound.Count == 0) return [];
        var views = await CurrentWorkflowVersions.ClosureOfAsync(workflowDb,
            bound.Select(item => WorkflowVersionView.Read(item.Automation.WorkflowId, item.Definition)).OfType<WorkflowVersionView>().DistinctBy(view => view.WorkflowId).ToArray(), cancellationToken);
        var deviceIds = bound.SelectMany(item => AutomationInputReferenceReader.BoundDevices(item.Automation.InputParametersJson, item.Parameters))
            .Concat(SubWorkflowArgumentReferences.DevicesOf(views.Values)).Distinct().ToArray();
        var deviceTypes = await db.LogicalDevices.AsNoTracking().Where(device => deviceIds.Contains(device.Id))
            .ToDictionaryAsync(device => device.Id, device => device.DeviceType, cancellationToken);
        return bound.SelectMany(item => AutomationInputReferenceReader.Read(item.Automation.Id, item.Automation.InputParametersJson,
            item.Parameters, item.Definition, deviceTypes, id => views.GetValueOrDefault(id))).ToArray();
    }
}
