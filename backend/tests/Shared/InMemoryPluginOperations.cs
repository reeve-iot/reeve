using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins.Operations;

namespace Reeve.Tests.Shared;

internal sealed class InMemoryPluginOperations : IPluginOperations
{
    private readonly List<PluginOperation> operations = [];

    public IReadOnlyList<PluginOperation> All
    {
        get { lock (operations) return [.. operations]; }
    }

    public Task<PluginOperation> BeginAsync(PluginOperationStart start, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (operations)
        {
            if (operations.Find(row => row.PluginTypeId == start.PluginTypeId && row.FinishedUtc is null) is { } running)
                throw new PluginOperationRunningException(running);

            var operation = new PluginOperation(
                start.Kind, start.PluginTypeId, start.RepositoryId, start.FromVersion, start.ToVersion, start.ActorUserId,
                "replica-1", DateTimeOffset.UnixEpoch, start.IsSubscriptionAttempt);
            operations.Add(operation);
            return Task.FromResult(operation);
        }
    }

    public Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.EnterPool(DateTimeOffset.UnixEpoch), cancellationToken);

    public Task RequestAbandonAsync(Guid intentId, CancellationToken cancellationToken) =>
        All.SingleOrDefault(operation => operation.FinishedUtc is null && operation.WorkloadUpdateIntentIds.Contains(intentId)) is { } owner
            ? ChangeAsync(owner.Id, operation => operation.RequestAbandon(DateTimeOffset.UnixEpoch), cancellationToken)
            : Task.CompletedTask;

    public async Task<bool> ConcludeAsync(
        PluginOperation judged, PluginOperationOutcome outcome, string? reasonCode, string? reason, CancellationToken cancellationToken)
    {
        var concluded = false;
        await ChangeAsync(judged.Id, operation =>
        {
            concluded = !operation.HasMovedSince(judged);
            if (concluded)
                operation.Conclude(outcome, reasonCode, reason, DateTimeOffset.UnixEpoch);
        }, cancellationToken);
        return concluded;
    }

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Conclude(PluginOperationOutcome.Completed, null, null, DateTimeOffset.UnixEpoch), cancellationToken);

    public async Task<bool> FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken)
    {
        var failed = false;
        await ChangeAsync(operationId, operation =>
        {
            failed = operation.CommittedUtc is null;
            operation.Conclude(
                failed ? PluginOperationOutcome.Failed : PluginOperationOutcome.Completed, reasonCode, reason, DateTimeOffset.UnixEpoch);
        }, cancellationToken);
        return failed;
    }

    public Task<IReadOnlyList<PluginOperation>> OpenAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PluginOperation>>([.. All.Where(operation => operation.FinishedUtc is null)]);

    public Task<IReadOnlyList<PluginOperation>> LatestPerTypeAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PluginOperation>>([.. All.GroupBy(operation => operation.PluginTypeId).Select(group => group.Last())]);

    private Task ChangeAsync(Guid operationId, Action<PluginOperation> change, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (operations)
            change(operations.Single(operation => operation.Id == operationId));
        return Task.CompletedTask;
    }
}
