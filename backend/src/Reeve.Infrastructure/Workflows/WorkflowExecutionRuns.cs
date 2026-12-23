#pragma warning disable RWMACHINE001
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Common;
using Reeve.Application.Workflows;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using ReeveWorkflow.Machine;

namespace Reeve.Infrastructure.Workflows;

public sealed record WorkflowExecutionFilter(
    Guid? WorkflowId = null,
    IReadOnlyCollection<WorkflowExecutionStateStatus>? Statuses = null,
    IReadOnlyCollection<Guid>? ExecutionIds = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null);

public sealed class WorkflowExecutionRuns(IMachineRunStore machineRuns, IServiceScopeFactory scopes)
{
    private const int MaxPageSize = 500;

    public async Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(
        WorkflowExecutionFilter filter, int page, int pageSize, CancellationToken cancellationToken)
    {
        var (number, size) = Paging.ClampPage(page, pageSize, MaxPageSize);
        var query = new MachineRunQuery
        {
            WorkflowId = filter.WorkflowId,
            Statuses = filter.Statuses is { } statuses ? MachineRunViews.StatusesOf(statuses) : null,
            ExecutionIds = filter.ExecutionIds,
            StartedFrom = filter.FromUtc,
            StartedUntil = filter.ToUtc,
            Page = number,
            PageSize = size,
        };
        var rows = (await machineRuns.ListAsync(query, cancellationToken).ConfigureAwait(false)).Rows;
        if (rows.Count == 0)
            return [];

        var versionIds = rows.Select(row => row.RootVersionId).OfType<Guid>().Distinct().ToList();
        await using var scope = scopes.CreateAsyncScope();
        var numbers = await VersionNumbersAsync(
            scope.ServiceProvider.GetRequiredService<WorkflowDbContext>(), versionIds, cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(row => MachineRunViews.ToStateRow(row, VersionNumberOf(row.RootVersionId, numbers)))];
    }

    public async Task<WorkflowExecutionStateRow?> FindAsync(Guid executionId, CancellationToken cancellationToken) =>
        await machineRuns.FindAsync(executionId, cancellationToken).ConfigureAwait(false) is { } snapshot
            ? await DetailOfAsync(snapshot, cancellationToken).ConfigureAwait(false)
            : null;

    private async Task<WorkflowExecutionStateRow> DetailOfAsync(MachineRunSnapshot snapshot, CancellationToken cancellationToken)
    {
        var image = RunImageSerializer.Deserialize(snapshot.Image);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var history = await db.WorkflowExecutionLogs.AsNoTracking()
            .FirstOrDefaultAsync(log => log.Id == snapshot.Row.ExecutionId, cancellationToken).ConfigureAwait(false);
        var numbers = await VersionNumbersAsync(db, [image.RootVersionId], cancellationToken).ConfigureAwait(false);
        return MachineRunViews.ToDetailRow(
            snapshot.Row, image, history, VersionNumberOf(image.RootVersionId, numbers));
    }

    private static Task<Dictionary<Guid, int>> VersionNumbersAsync(
        WorkflowDbContext db, List<Guid> versionIds, CancellationToken cancellationToken) =>
        db.WorkflowVersions.AsNoTracking()
            .Where(version => versionIds.Contains(version.Id))
            .ToDictionaryAsync(version => version.Id, version => version.VersionNumber, cancellationToken);

    private static int VersionNumberOf(Guid? versionId, Dictionary<Guid, int> numbers) =>
        versionId is { } id ? numbers.GetValueOrDefault(id) : 0;
}
