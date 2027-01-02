using Microsoft.EntityFrameworkCore;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Geofences.Reconciling;
using Reeve.Infrastructure.Helpers.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

internal sealed record PublishedHead(Guid Id, string Name, Guid OwnerId, Guid VersionId);

internal interface INamedObjects
{
    WorkflowDbContext WorkflowDb { get; }

    Task<IReadOnlySet<Guid>> MissingAsync(MissingReferenceKind kind, IEnumerable<Guid> named, CancellationToken cancellationToken);

    Task<IReadOnlyList<PublishedHead>> PublishedAsync(IReadOnlyCollection<Guid> workflowIds, CancellationToken cancellationToken);

    Task<WorkflowClosureLookup> ClosuresAsync(CancellationToken cancellationToken);
}

internal sealed class StoredObjects(ReeveDbContext? db, WorkflowDbContext? workflowDb) : INamedObjects
{
    private ReeveDbContext Db => db
        ?? throw new InvalidOperationException("Stored objects cannot be read without the application context.");

    public WorkflowDbContext WorkflowDb => workflowDb
        ?? throw new InvalidOperationException("Workflows cannot be read without the workflow context.");

    public Task<IReadOnlySet<Guid>> MissingAsync(MissingReferenceKind kind, IEnumerable<Guid> named, CancellationToken cancellationToken) =>
        AbsentAsync(kind switch
        {
            MissingReferenceKind.Device => Db.LogicalDevices.Select(device => device.Id),
            MissingReferenceKind.Helper => Db.Helpers.Select(helper => helper.Id),
            MissingReferenceKind.Scene => Db.Scenes.Select(scene => scene.Id),
            MissingReferenceKind.Geofence => Db.Geofences.Select(geofence => geofence.Id),
            MissingReferenceKind.Workflow => WorkflowDb.Workflows.Select(workflow => workflow.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        }, named, cancellationToken);

    public async Task<IReadOnlyList<PublishedHead>> PublishedAsync(IReadOnlyCollection<Guid> workflowIds,
        CancellationToken cancellationToken) =>
        await WorkflowDb.Workflows.AsNoTracking()
            .Where(workflow => workflowIds.Contains(workflow.Id) && workflow.CurrentVersionId != null)
            .Select(workflow => new PublishedHead(workflow.Id, workflow.Name, workflow.CreatedByUserId, workflow.CurrentVersionId!.Value))
            .ToListAsync(cancellationToken);

    public Task<WorkflowClosureLookup> ClosuresAsync(CancellationToken cancellationToken) =>
        WorkflowClosureLookup.LoadAsync(WorkflowDb, cancellationToken);

    private static async Task<IReadOnlySet<Guid>> AbsentAsync(IQueryable<Guid> existing, IEnumerable<Guid> named,
        CancellationToken cancellationToken)
    {
        var ids = named.Distinct().ToArray();
        if (ids.Length == 0) return new HashSet<Guid>();
        return ids.Except(await existing.Where(id => ids.Contains(id)).ToListAsync(cancellationToken)).ToHashSet();
    }
}

public sealed class HeldObjects(
    IConfigView<DeviceState> devices,
    IConfigView<HelperState> helpers,
    IConfigView<GeofenceState> geofences,
    IConfigView<WorkflowDefinitionState> workflows)
{
    internal string WorkflowName(Guid workflowId) => workflows.Current.Find(workflowId)?.Name ?? string.Empty;

    internal INamedObjects ForOneRead(ReeveDbContext db, WorkflowDbContext workflowDb) =>
        new Read(this, new StoredObjects(db, workflowDb));

    private sealed class Read(HeldObjects held, StoredObjects stored) : INamedObjects
    {
        private Task<WorkflowClosureLookup>? closures;

        public WorkflowDbContext WorkflowDb => stored.WorkflowDb;

        public Task<IReadOnlySet<Guid>> MissingAsync(MissingReferenceKind kind, IEnumerable<Guid> named,
            CancellationToken cancellationToken) =>
            kind switch
            {
                MissingReferenceKind.Device => held.AbsentDevices(named),
                MissingReferenceKind.Helper => Absent(named, held.HelperIds()),
                MissingReferenceKind.Geofence => Absent(named, held.GeofenceIds()),
                MissingReferenceKind.Workflow => Absent(named, held.WorkflowIds()),
                _ => stored.MissingAsync(kind, named, cancellationToken),
            };

        public Task<IReadOnlyList<PublishedHead>> PublishedAsync(IReadOnlyCollection<Guid> workflowIds,
            CancellationToken cancellationToken) =>
            Task.FromResult(held.Published(workflowIds));

        public Task<WorkflowClosureLookup> ClosuresAsync(CancellationToken cancellationToken) =>
            closures ??= stored.ClosuresAsync(cancellationToken);

        private static Task<IReadOnlySet<Guid>> Absent(IEnumerable<Guid> named, Func<Guid, bool> exists) =>
            Task.FromResult<IReadOnlySet<Guid>>(named.Where(id => !exists(id)).ToHashSet());
    }

    internal Task<IReadOnlySet<Guid>> AbsentDevices(IEnumerable<Guid> named)
    {
        var held = devices.Current.Devices;
        return Task.FromResult<IReadOnlySet<Guid>>(named.Where(id => !held.ContainsKey(id)).ToHashSet());
    }

    private Func<Guid, bool> HelperIds() => helpers.Current.Helpers.ContainsKey;

    private Func<Guid, bool> GeofenceIds() => geofences.Current.Areas.Select(area => area.Id).ToHashSet().Contains;

    private Func<Guid, bool> WorkflowIds()
    {
        var state = workflows.Current;
        return id => state.Find(id) is not null;
    }

    private IReadOnlyList<PublishedHead> Published(IReadOnlyCollection<Guid> workflowIds)
    {
        var state = workflows.Current;
        return
        [
            .. workflowIds.Distinct()
                .Select(state.Find)
                .OfType<WorkflowRow>()
                .Where(row => row.CurrentVersionId is not null)
                .Select(row => new PublishedHead(row.Id, row.Name, row.CreatedByUserId, row.CurrentVersionId!.Value)),
        ];
    }
}
