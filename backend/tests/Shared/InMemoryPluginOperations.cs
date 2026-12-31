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
                "replica-1", DateTimeOffset.UnixEpoch);
            operations.Add(operation);
            return Task.FromResult(operation);
        }
    }

    public Task EnterPoolAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.EnterPool(DateTimeOffset.UnixEpoch), cancellationToken);

    public Task AwaitContainersAsync(Guid operationId, Guid? workloadUpdateIntentId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.AwaitContainers(workloadUpdateIntentId, DateTimeOffset.UnixEpoch), cancellationToken);

    public Task DoneAsync(Guid operationId, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Finish(DateTimeOffset.UnixEpoch), cancellationToken);

    public Task FailAsync(Guid operationId, string reasonCode, string reason, CancellationToken cancellationToken) =>
        ChangeAsync(operationId, operation => operation.Fail(reasonCode, reason, DateTimeOffset.UnixEpoch), cancellationToken);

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
