using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;

namespace Reeve.Infrastructure.Devices.MissingReferences;

public sealed record ReferenceState(
    IReadOnlyList<ReferencingWorkflow> Workflows,
    IReadOnlyList<ReferencingScene> Scenes,
    IReadOnlyList<ReferencingSceneAction> SceneActions,
    IReadOnlyList<ReferencingDashboard> Dashboards,
    IReadOnlyList<ReferencingAutomation> Automations,
    IReadOnlyList<OpenFinding> Findings);

public sealed record ReferencingWorkflow(Guid Id, string Name, Guid? CurrentVersionId, int? ExecutionTimeoutSeconds, string? RetryPolicyJson);

public sealed record ReferencingScene(Guid Id, string Name);

public sealed record ReferencingSceneAction(Guid Id, Guid SceneId, Guid LogicalDeviceId);

public sealed record ReferencingDashboard(Guid Id, string Name, DateTimeOffset UpdatedAtUtc);

public sealed record ReferencingAutomation(Guid Id, string Name, bool StoppedForRemovedDevice);

public sealed record OpenFinding(Guid Id, FindingSeverity Severity);

public static class ReferencesConfigGroup
{
    public static IServiceCollection AddReferencesConfigGroup(this IServiceCollection services) =>
        services.AddConfigSnapshot<ReferenceState, ReferenceState>(ConfigGroup.References, LoadAsync, (stored, _) => stored);

    internal static async Task<ReferenceState> LoadAsync(ConfigurationRead read, CancellationToken cancellationToken)
    {
        var workflows = await read.Workflows.Workflows.OrderBy(workflow => workflow.Id)
            .Select(workflow => new ReferencingWorkflow(
                workflow.Id, workflow.Name, workflow.CurrentVersionId, workflow.ExecutionTimeoutSeconds, workflow.RetryPolicyJson))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var scenes = await read.Db.Scenes.OrderBy(scene => scene.Id)
            .Select(scene => new ReferencingScene(scene.Id, scene.Name))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var actions = await read.Db.SceneDeviceActions.OrderBy(action => action.Id)
            .Select(action => new ReferencingSceneAction(action.Id, action.SceneId, action.LogicalDeviceId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var dashboards = await read.Db.SharedDashboards.OrderBy(dashboard => dashboard.Id)
            .Select(dashboard => new ReferencingDashboard(dashboard.Id, dashboard.Name, dashboard.UpdatedAtUtc))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var stopped = read.Db.Automations.Where(RemovedDeviceStop.Rule);
        var automations = await read.Db.Automations.OrderBy(automation => automation.Id)
            .Select(automation => new ReferencingAutomation(
                automation.Id, automation.Name, stopped.Any(candidate => candidate.Id == automation.Id)))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var findings = await read.Db.DeviceModelFindings.Where(finding => finding.ClearedAtUtc == null)
            .OrderBy(finding => finding.Id)
            .Select(finding => new OpenFinding(finding.Id, finding.Severity))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ReferenceState(workflows, scenes, actions, dashboards, automations, findings);
    }
}
