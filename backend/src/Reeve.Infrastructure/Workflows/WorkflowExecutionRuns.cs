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

public sealed class WorkflowExecutionRuns(IWorkflowExecutionStateStore stateStore, IMachineRunStore machineRuns, IServiceScopeFactory scopes)
{
    private const int MaxPageSize = 500;

    public async Task<IReadOnlyList<WorkflowExecutionStateRow>> ListAsync(
        WorkflowExecutionFilter filter, int page, int pageSize, CancellationToken cancellationToken)
    {
        var (number, size) = Paging.ClampPage(page, pageSize, MaxPageSize);
        var machine = await MachineRowsAsync(filter, number, size, cancellationToken).ConfigureAwait(false);
        if (machine.Count == 0)
            return await EnginePageAsync(filter, number, size, cancellationToken).ConfigureAwait(false);

        var engine = await EngineRowsAsync(filter, number, size, cancellationToken).ConfigureAwait(false);
        return
        [
            .. engine.Concat(machine)
                .DistinctBy(row => row.ExecutionId)
                .OrderByDescending(row => row.StartedAtUtc)
                .ThenByDescending(row => row.ExecutionId)
                .ApplyPage(number, size, MaxPageSize),
        ];
    }

    public async Task<WorkflowExecutionStateRow?> FindAsync(Guid executionId, CancellationToken cancellationToken) =>
        await machineRuns.FindAsync(executionId, cancellationToken).ConfigureAwait(false) is { } snapshot
            ? await DetailOfAsync(snapshot, cancellationToken).ConfigureAwait(false)
            : await stateStore.GetByIdAsync(executionId, cancellationToken).ConfigureAwait(false);

    private async Task<List<WorkflowExecutionStateRow>> EngineRowsAsync(
        WorkflowExecutionFilter filter, int pages, int pageSize, CancellationToken cancellationToken)
    {
        var read = new List<WorkflowExecutionStateRow>();
        for (var page = 1; page <= pages; page++)
        {
            var rows = await EnginePageAsync(filter, page, pageSize, cancellationToken).ConfigureAwait(false);
            read.AddRange(rows);
            if (rows.Count < pageSize)
                break;
        }

        return read;
    }

    private Task<IReadOnlyList<WorkflowExecutionStateRow>> EnginePageAsync(
        WorkflowExecutionFilter filter, int page, int pageSize, CancellationToken cancellationToken) =>
        stateStore.ListAsync(
            filter.WorkflowId, filter.Statuses?.ToArray(), filter.FromUtc, filter.ToUtc, page, pageSize,
            filter.ExecutionIds, cancellationToken);

    private async Task<IReadOnlyList<WorkflowExecutionStateRow>> MachineRowsAsync(
        WorkflowExecutionFilter filter, int pages, int pageSize, CancellationToken cancellationToken)
    {
        var query = new MachineRunQuery
        {
            WorkflowId = filter.WorkflowId,
            Statuses = filter.Statuses is { } statuses ? MachineRunViews.StatusesOf(statuses) : null,
            ExecutionIds = filter.ExecutionIds,
            StartedFrom = filter.FromUtc,
            StartedUntil = filter.ToUtc,
            PageSize = pageSize,
        };
        var read = new List<MachineRunRow>();
        for (var page = 1; page <= pages; page++)
        {
            var answer = await machineRuns.ListAsync(query with { Page = page }, cancellationToken).ConfigureAwait(false);
            read.AddRange(answer.Rows);
            if (!answer.HasMore)
                break;
        }

        if (read.Count == 0)
            return [];

        var versionIds = read.Select(row => row.RootVersionId).OfType<Guid>().Distinct().ToList();
        await using var scope = scopes.CreateAsyncScope();
        var numbers = await VersionNumbersAsync(
            scope.ServiceProvider.GetRequiredService<WorkflowDbContext>(), versionIds, cancellationToken).ConfigureAwait(false);
        return [.. read.Select(row => MachineRunViews.ToStateRow(row, VersionNumberOf(row.RootVersionId, numbers)))];
    }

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
