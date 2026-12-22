#pragma warning disable RWMACHINE001
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Workflows;

public sealed class WorkflowActiveRuns(IWorkflowExecutionStateStore stateStore, IMachineRunStore machineRuns, IServiceScopeFactory scopes)
{
    public async Task<IReadOnlyList<WorkflowExecutionStateRow>> ListNewestAsync(
        Guid workflowId, int take, CancellationToken cancellationToken)
    {
        var rows = await stateStore.ListAsync(
            workflowId, [.. WorkflowRunCanceller.LiveStatuses], pageSize: take, cancellationToken: cancellationToken).ConfigureAwait(false);
        var machine = await MachineRowsAsync(workflowId, cancellationToken).ConfigureAwait(false);
        return [.. rows.Concat(machine).OrderByDescending(row => row.StartedAtUtc).Take(take)];
    }

    private async Task<IReadOnlyList<WorkflowExecutionStateRow>> MachineRowsAsync(Guid workflowId, CancellationToken cancellationToken)
    {
        var rows = await machineRuns.ListUnfinishedAsync(workflowId, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
            return [];

        var pins = await machineRuns.FindPinnedAsync(null, [workflowId], cancellationToken).ConfigureAwait(false);
        var rootVersionOf = pins.ToLookup(pin => pin.ExecutionId, pin => pin.VersionId);
        var versionIds = pins.Select(pin => pin.VersionId).Distinct().ToList();
        await using var scope = scopes.CreateAsyncScope();
        var numbers = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowVersions.AsNoTracking()
            .Where(version => versionIds.Contains(version.Id))
            .ToDictionaryAsync(version => version.Id, version => version.VersionNumber, cancellationToken).ConfigureAwait(false);

        return
        [
            .. rows.SelectMany(
                row => rootVersionOf[row.ExecutionId],
                (row, versionId) => MachineRunViews.ToStateRow(row, numbers[versionId])),
        ];
    }
}
