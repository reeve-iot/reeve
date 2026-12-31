using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Application.Dependents;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed class DependentsReader(ReeveDbContext db, WorkflowDbContext workflowDb, IAuthorizationService authorization) : IDependentsReader
{
    private const string AutomationDependent = "automation";
    private const string WorkflowDependent = "workflow";
    private const string DashboardDependent = "dashboard";

    public async Task<IReadOnlyList<DependentResponse>> OfSceneAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken)
    {
        if (!await db.Scenes.AnyAsync(scene => scene.Id == sceneId, cancellationToken).ConfigureAwait(false)
            || !await authorization.CanAccessSceneAsync(userId, sceneId, cancellationToken).ConfigureAwait(false))
            throw new SceneNotFoundException(sceneId);

        var permissions = await authorization.GetPermissionCodesAsync(userId, cancellationToken).ConfigureAwait(false);
        var dependents = await AutomationsAndWorkflowsAsync(userId, permissions, MissingReferenceKind.Scene, sceneId, cancellationToken).ConfigureAwait(false);
        if (permissions.Contains(PermissionCodes.DashboardsView))
            dependents.AddRange(await DashboardsAsync(userId, sceneId, cancellationToken).ConfigureAwait(false));
        return Ordered(dependents);
    }

    public async Task<IReadOnlyList<DependentResponse>> OfWorkflowAsync(Guid userId, Guid workflowId, CancellationToken cancellationToken)
    {
        if (!await workflowDb.Workflows.AnyAsync(workflow => workflow.Id == workflowId && workflow.CreatedByUserId == userId, cancellationToken).ConfigureAwait(false))
            throw new WorkflowNotFoundException(workflowId);

        var permissions = await authorization.GetPermissionCodesAsync(userId, cancellationToken).ConfigureAwait(false);
        return Ordered(await AutomationsAndWorkflowsAsync(userId, permissions, MissingReferenceKind.Workflow, workflowId, cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<DependentResponse>> OfGeofenceAsync(Guid userId, Guid geofenceId, CancellationToken cancellationToken)
    {
        if (!await db.Geofences.AnyAsync(geofence => geofence.Id == geofenceId, cancellationToken).ConfigureAwait(false))
            throw new KeyNotFoundException($"Geofence with ID {geofenceId} not found.");

        var permissions = await authorization.GetPermissionCodesAsync(userId, cancellationToken).ConfigureAwait(false);
        return Ordered(await AutomationsAndWorkflowsAsync(userId, permissions, MissingReferenceKind.Geofence, geofenceId, cancellationToken).ConfigureAwait(false));
    }

    private async Task<List<DependentResponse>> AutomationsAndWorkflowsAsync(Guid userId, IReadOnlyCollection<string> permissions,
        MissingReferenceKind kind, Guid targetId, CancellationToken cancellationToken)
    {
        if (!permissions.Contains(PermissionCodes.AutomationsManage)) return [];

        var automations = await db.Automations.AsNoTracking().Include(automation => automation.Triggers)
            .Where(automation => automation.CreatedByUserId == userId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var naming = await MissingReferenceReader.AutomationsNamingAsync(workflowDb, automations, kind, targetId, cancellationToken).ConfigureAwait(false);
        var dependents = automations
            .Where(automation => naming.Contains(automation.Id) || (kind == MissingReferenceKind.Workflow && automation.WorkflowId == targetId))
            .Select(automation => new DependentResponse(AutomationDependent, automation.Id, automation.Name)
            {
                BlocksDeletion = kind == MissingReferenceKind.Workflow && automation.WorkflowId == targetId,
            })
            .ToList();
        var workflows = await MissingReferenceReader.WorkflowsNamingAsync(workflowDb, userId, kind, targetId, cancellationToken).ConfigureAwait(false);
        dependents.AddRange(workflows.Select(workflow => new DependentResponse(WorkflowDependent, workflow.Id, workflow.Name)));
        return dependents;
    }

    private async Task<IEnumerable<DependentResponse>> DashboardsAsync(Guid userId, Guid sceneId, CancellationToken cancellationToken)
    {
        var shared = await db.SharedDashboards.AsNoTracking()
            .Select(dashboard => new { dashboard.Id, dashboard.Name, dashboard.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var personal = await db.UserDashboards.AsNoTracking().Where(dashboard => dashboard.UserId == userId)
            .Select(dashboard => new { dashboard.Id, dashboard.Name, dashboard.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return shared.Concat(personal)
            .Where(dashboard => DashboardDefinitionDeviceReferenceReader.ReadScenes(dashboard.DefinitionJson).Contains(sceneId))
            .Select(dashboard => new DependentResponse(DashboardDependent, dashboard.Id, dashboard.Name));
    }

    private static IReadOnlyList<DependentResponse> Ordered(IEnumerable<DependentResponse> dependents) =>
        dependents.OrderBy(item => item.Kind, StringComparer.Ordinal).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToList();
}
