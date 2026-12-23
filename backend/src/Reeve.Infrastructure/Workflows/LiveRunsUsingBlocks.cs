#pragma warning disable RWMACHINE001
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows;

public sealed class LiveRunsUsingBlocks(IServiceScopeFactory scopes, IMachineRunStore machineRuns) : ILiveRunsUsingBlocks
{
    public async Task<IReadOnlyList<LiveBlockRun>> ListAsync(
        IReadOnlyCollection<string> blockTypeIds, CancellationToken cancellationToken)
    {
        if (blockTypeIds.Count == 0)
            return [];

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var live = await MachineRunsAsync(db, cancellationToken).ConfigureAwait(false);
        if (live.Count == 0)
            return [];

        var named = live.SelectMany(run => run.Versions).Distinct().ToList();
        var definitions = await db.WorkflowVersions.AsNoTracking()
            .Where(version => named.Contains(version.Id))
            .Select(version => new { version.Id, version.DefinitionJson })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var wanted = new HashSet<string>(blockTypeIds, StringComparer.OrdinalIgnoreCase);
        var holding = definitions
            .Where(version => WorkflowDefinitionBlockTypes.Collect(version.DefinitionJson).Any(wanted.Contains))
            .Select(version => version.Id)
            .ToHashSet();

        var usingRuns = live.Where(run => run.Versions.Any(holding.Contains)).ToList();
        if (usingRuns.Count == 0)
            return [];

        var usedWorkflowIds = usingRuns.Select(state => state.WorkflowId).Distinct().ToList();
        var names = await db.Workflows.AsNoTracking()
            .Where(workflow => usedWorkflowIds.Contains(workflow.Id))
            .Select(workflow => new { workflow.Id, workflow.Name })
            .ToDictionaryAsync(workflow => workflow.Id, workflow => workflow.Name, cancellationToken).ConfigureAwait(false);

        return usingRuns
            .Select(run => new LiveBlockRun(run.ExecutionId, run.WorkflowId, names.GetValueOrDefault(run.WorkflowId), run.Status))
            .OrderBy(run => run.WorkflowName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(run => run.ExecutionId)
            .ToList();
    }

    private sealed record LiveRun(Guid ExecutionId, Guid WorkflowId, WorkflowExecutionStateStatus Status, IReadOnlyCollection<Guid> Versions);
    private async Task<IReadOnlyList<LiveRun>> MachineRunsAsync(WorkflowDbContext db, CancellationToken cancellationToken)
    {
        var rows = await machineRuns.ListUnfinishedAsync(null, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return [];

        var workflowIds = await db.Workflows.AsNoTracking()
            .Select(workflow => workflow.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var pins = (await machineRuns.FindPinnedAsync(null, workflowIds, cancellationToken).ConfigureAwait(false))
            .ToLookup(pin => pin.ExecutionId, pin => pin.VersionId);

        return
        [
            .. rows.Select(row => new LiveRun(
                row.ExecutionId, row.WorkflowId, MachineRunViews.StatusOf(row), [.. pins[row.ExecutionId]])),
        ];
    }
}
