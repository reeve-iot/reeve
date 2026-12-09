using Microsoft.EntityFrameworkCore;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.ModelFindings;

public sealed class EfDeviceModelFindingQuery(ReeveDbContext db, WorkflowDbContext workflowDb) : IDeviceModelFindingQuery
{
    private const string WorkflowObjectType = "workflow";
    private const string AutomationObjectType = "automation";

    public async Task<IReadOnlyList<DeviceModelFinding>> ReadForDeviceAsync(Guid deviceId, CancellationToken cancellationToken) =>
        await db.DeviceModelFindings.AsNoTracking().Where(f => f.DeviceId == deviceId && f.ClearedAtUtc == null)
            .OrderByDescending(f => f.CreatedAtUtc).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<DeviceModelFinding>> ReadForObjectAsync(string objectType, Guid objectId, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid> { objectId };
        var calledIds = new HashSet<Guid>();
        if (objectType == AutomationObjectType)
        {
            var workflowId = await db.Automations.AsNoTracking().Where(a => a.Id == objectId).Select(a => (Guid?)a.WorkflowId).SingleOrDefaultAsync(cancellationToken);
            if (workflowId.HasValue)
            {
                ids.Add(workflowId.Value);
                calledIds.UnionWith((await WorkflowClosureLookup.LoadAsync(db, cancellationToken)).Of(workflowId.Value).Skip(1));
            }
        }
        return await db.DeviceModelFindings.AsNoTracking().Where(f => f.ClearedAtUtc == null
                && ((ids.Contains(f.ObjectId) && (f.ObjectType == objectType || objectType == AutomationObjectType && f.ObjectType == WorkflowObjectType))
                    || (f.ObjectType == WorkflowObjectType && f.Severity == FindingSeverity.Error && calledIds.Contains(f.ObjectId))))
            .OrderByDescending(f => f.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<DeviceModelFindingObject, string>> ReadObjectNamesAsync(
        IReadOnlyCollection<DeviceModelFindingObject> objects, CancellationToken cancellationToken)
    {
        var names = new Dictionary<DeviceModelFindingObject, string>();
        Guid[] Ids(string type) => objects.Where(item => item.ObjectType == type).Select(item => item.ObjectId).Distinct().ToArray();
        void Add(string type, IEnumerable<(Guid Id, string Name)> rows)
        {
            foreach (var (id, name) in rows) names[new DeviceModelFindingObject(type, id)] = name;
        }

        var devices = Ids("device");
        var automations = Ids(AutomationObjectType);
        var scenes = Ids("scene");
        var workflows = Ids(WorkflowObjectType);
        var profiles = Ids("babymonitor");
        var meters = Ids("utility-meter");
        if (devices.Length > 0)
            Add("device", (await db.LogicalDevices.AsNoTracking().Where(item => devices.Contains(item.Id))
                .Select(item => new { item.Id, Name = item.FriendlyName }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        if (automations.Length > 0)
            Add(AutomationObjectType, (await db.Automations.AsNoTracking().Where(item => automations.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        if (scenes.Length > 0)
            Add("scene", (await db.Scenes.AsNoTracking().Where(item => scenes.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        if (profiles.Length > 0)
            Add("babymonitor", (await db.BabyMonitorProfiles.AsNoTracking().Where(item => profiles.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        if (meters.Length > 0)
            Add("utility-meter", (await db.UtilityMeters.AsNoTracking().Where(item => meters.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        if (workflows.Length > 0)
            Add(WorkflowObjectType, (await workflowDb.Workflows.AsNoTracking().Where(item => workflows.Contains(item.Id))
                .Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken)).Select(item => (item.Id, item.Name)));
        return names;
    }

    public async Task<IReadOnlyDictionary<Guid, int>> CountOpenErrorsByObjectAsync(string objectType, IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        if (objectType == AutomationObjectType) return await AutomationModelBlock.CountAsync(db, objectIds, cancellationToken);
        return await CountAsync(objectType, objectIds, FindingSeverity.Error, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, int>> CountOpenWarningsByObjectAsync(string objectType, IReadOnlyCollection<Guid> objectIds, CancellationToken cancellationToken)
    {
        if (objectType == AutomationObjectType) return await AutomationModelBlock.CountWarningsAsync(db, objectIds, cancellationToken);
        return await CountAsync(objectType, objectIds, FindingSeverity.Warning, cancellationToken);
    }

    private async Task<IReadOnlyDictionary<Guid, int>> CountAsync(string objectType, IReadOnlyCollection<Guid> objectIds, FindingSeverity severity, CancellationToken cancellationToken) =>
        await db.DeviceModelFindings.AsNoTracking().Where(f => f.ObjectType == objectType && objectIds.Contains(f.ObjectId)
                && f.ClearedAtUtc == null && f.Severity == severity)
            .GroupBy(f => f.ObjectId).Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, cancellationToken);
}
