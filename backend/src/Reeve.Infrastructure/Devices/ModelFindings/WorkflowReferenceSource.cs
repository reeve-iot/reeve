using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class WorkflowReferenceSource(ReeveDbContext db, WorkflowDbContext workflowDb) : IDeviceReferenceSource
{
    public string ObjectType => "workflow";

    public async Task<IReadOnlyList<DeviceReference>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var versions = await CurrentWorkflowVersions.MentioningAsync(workflowDb, deviceId, cancellationToken);
        var references = versions.SelectMany(version => WorkflowReferenceDefinitionReader.Read(version.WorkflowId, version.DefinitionJson)).ToList();
        var mentioning = versions.Select(version => WorkflowVersionView.Read(version.WorkflowId, version.DefinitionJson)).OfType<WorkflowVersionView>().ToList();
        var callers = await CurrentWorkflowVersions.CallerViewsOfAsync(workflowDb, mentioning.Select(view => view.WorkflowId).ToArray(), cancellationToken);
        references.AddRange(await ReadArgumentsAsync([.. mentioning, .. callers], cancellationToken));
        return references.Where(reference => reference.DeviceId == deviceId).DistinctBy(Identity).ToArray();
    }

    public async Task<IReadOnlyList<DeviceReference>> ReadForObjectsAsync(IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        var versions = await (from workflow in workflowDb.Workflows.AsNoTracking()
                join version in workflowDb.WorkflowVersions.AsNoTracking() on workflow.CurrentVersionId equals (Guid?)version.Id
                where objectIds.Contains(workflow.Id)
                select new { workflow.Id, version.DefinitionJson })
            .ToListAsync(cancellationToken);
        var references = versions.SelectMany(version => WorkflowReferenceDefinitionReader.Read(version.Id, version.DefinitionJson)).ToList();
        references.AddRange(await ReadArgumentsAsync(versions.Select(version => WorkflowVersionView.Read(version.Id, version.DefinitionJson)),
            cancellationToken));
        return references.DistinctBy(Identity).ToArray();
    }

    public Task<IReadOnlyList<Guid>> ReadCallersOfWorkflowAsync(Guid calleeWorkflowId, CancellationToken cancellationToken) =>
        CurrentWorkflowVersions.CallersOfAsync(workflowDb, calleeWorkflowId, cancellationToken);

    private static (Guid ObjectId, string Reference, Guid DeviceId) Identity(DeviceReference reference) =>
        (reference.ObjectId, reference.Reference, reference.DeviceId);

    private async Task<IReadOnlyList<DeviceReference>> ReadArgumentsAsync(IEnumerable<WorkflowVersionView?> versions, CancellationToken cancellationToken)
    {
        var callers = versions.OfType<WorkflowVersionView>().Where(SubWorkflowArgumentReferences.PassesLiterals).DistinctBy(view => view.WorkflowId).ToArray();
        if (callers.Length == 0) return [];
        var views = await CurrentWorkflowVersions.ClosureOfAsync(workflowDb, callers, cancellationToken);
        var deviceIds = SubWorkflowArgumentReferences.DevicesOf(views.Values).ToArray();
        var deviceTypes = await db.LogicalDevices.AsNoTracking().Where(device => deviceIds.Contains(device.Id))
            .ToDictionaryAsync(device => device.Id, device => device.DeviceType, cancellationToken);
        return callers.SelectMany(view => SubWorkflowArgumentReferences.Read(view, id => views.GetValueOrDefault(id), deviceTypes)).ToArray();
    }
}
