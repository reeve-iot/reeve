using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Model;

namespace Reeve.Api.IntegrationTests.Automations;

internal sealed record MachineRunState(Guid ExecutionId, string State, string? ParkedKind, string? Outcome);

internal static class MachineRunProbe
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    public static async Task<IReadOnlyList<MachineRunState>> RunsOfAsync(IServiceProvider services, Guid workflowId)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.Database.SqlQuery<MachineRunState>(
            $"""
             SELECT execution_id AS "ExecutionId", state AS "State", parked_kind AS "ParkedKind", outcome AS "Outcome"
             FROM automation.machine_runs WHERE workflow_id = {workflowId}
             """).ToListAsync();
    }

    public static Task<MachineRunState> ParkedAsync(IServiceProvider services, Guid workflowId) =>
        ReachedAsync(services, workflowId, "Parked");

    public static Task<MachineRunState> FinishedAsync(IServiceProvider services, Guid workflowId) =>
        ReachedAsync(services, workflowId, "Finished");

    public static async Task<WorkflowExecutionLog> HistoryAsync(IServiceProvider services, Guid executionId)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.WorkflowStore().WorkflowExecutionLogs.AsNoTracking().SingleAsync(log => log.Id == executionId);
    }

    public static async Task<int> EngineRowsAsync(IServiceProvider services, Guid workflowId)
    {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().WorkflowStore();
        return await store.WorkflowExecutionStates.CountAsync(row => row.WorkflowId == workflowId)
            + await store.WorkflowSuspensions.CountAsync(row => row.WorkflowId == workflowId);
    }

    private static async Task<MachineRunState> ReachedAsync(IServiceProvider services, Guid workflowId, string state)
    {
        using var bound = new CancellationTokenSource(Bound);
        while (true)
        {
            var runs = await RunsOfAsync(services, workflowId);
            if (runs.Count == 1 && runs[0].State == state)
                return runs[0];
            if (bound.IsCancellationRequested)
                throw new TimeoutException($"No run of {workflowId} reached {state}: {string.Join(", ", runs)}");
            await Task.Delay(50);
        }
    }
}
