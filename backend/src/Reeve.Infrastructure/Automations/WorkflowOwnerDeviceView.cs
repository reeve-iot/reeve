using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Authorization;
using ReeveWorkflow.EntityFrameworkCore;

namespace Reeve.Infrastructure.Automations;

public enum OwnerDeviceAnswer
{
    MayView,
    MayNotView,
    Unknown,
}

public interface IWorkflowOwnerDeviceView
{
    Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid workflowId, Guid deviceId);

    Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid workflowId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken);

    Task<IReadOnlySet<Guid>> RunsWhoseOwnerMayViewAsync(
        IReadOnlyCollection<Guid> executionLogIds, Guid deviceId, CancellationToken cancellationToken);
}

public sealed class WorkflowOwnerDeviceView(
    IServiceScopeFactory scopeFactory,
    ILogger<WorkflowOwnerDeviceView> logger) : IWorkflowOwnerDeviceView
{
    private readonly object _pendingLock = new();
    private List<(Guid WorkflowId, Guid DeviceId, TaskCompletionSource<OwnerDeviceAnswer> Answer)> _pending = [];
    private bool _draining;

    public Task<OwnerDeviceAnswer> OwnerMayViewAsync(Guid workflowId, Guid deviceId)
    {
        var answer = new TaskCompletionSource<OwnerDeviceAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pendingLock)
        {
            _pending.Add((workflowId, deviceId, answer));
            if (_draining) return answer.Task;
            _draining = true;
        }

        _ = WithoutAmbientCaller(DrainAsync);
        return answer.Task;
    }

    public async Task<IReadOnlySet<Guid>> DevicesOwnerMayViewAsync(
        Guid workflowId, IReadOnlyCollection<Guid> deviceIds, CancellationToken cancellationToken)
    {
        if (deviceIds.Count == 0) return new HashSet<Guid>();

        var visible = await WithoutAmbientCaller(() =>
            VisibleAsync(deviceIds.Distinct().Select(deviceId => (workflowId, deviceId)).ToArray(), cancellationToken)).ConfigureAwait(false);
        return visible.Select(pair => pair.DeviceId).ToHashSet();
    }

    public Task<IReadOnlySet<Guid>> RunsWhoseOwnerMayViewAsync(
        IReadOnlyCollection<Guid> executionLogIds, Guid deviceId, CancellationToken cancellationToken) =>
        executionLogIds.Count == 0
            ? Task.FromResult<IReadOnlySet<Guid>>(new HashSet<Guid>())
            : WithoutAmbientCaller(() => RunsWhoseOwnerMayViewCoreAsync(executionLogIds, deviceId, cancellationToken));

    private static Task<T> WithoutAmbientCaller<T>(Func<Task<T>> lookup)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(lookup);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(lookup);
    }

    private static Task WithoutAmbientCaller(Func<Task> work)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return Task.Run(work);
        }

        using var flow = ExecutionContext.SuppressFlow();
        return Task.Run(work);
    }

    private async Task<IReadOnlySet<Guid>> RunsWhoseOwnerMayViewCoreAsync(
        IReadOnlyCollection<Guid> executionLogIds, Guid deviceId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var owners = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().WorkflowExecutionLogs
            .AsNoTracking()
            .Where(log => executionLogIds.Contains(log.Id))
            .Select(log => new { log.Id, log.Workflow.CreatedByUserId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var viewers = await scope.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .FilterViewersAsync(owners.Select(run => new DeviceViewer(run.CreatedByUserId, deviceId)).Distinct().ToArray(), cancellationToken)
            .ConfigureAwait(false);
        return owners.Where(run => viewers.Contains(new DeviceViewer(run.CreatedByUserId, deviceId))).Select(run => run.Id).ToHashSet();
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            List<(Guid WorkflowId, Guid DeviceId, TaskCompletionSource<OwnerDeviceAnswer> Answer)> batch;
            lock (_pendingLock)
            {
                if (_pending.Count == 0)
                {
                    _draining = false;
                    return;
                }
                batch = _pending;
                _pending = [];
            }

            IReadOnlySet<(Guid WorkflowId, Guid DeviceId)> visible;
            try
            {
                visible = await VisibleAsync(batch.Select(item => (item.WorkflowId, item.DeviceId)).Distinct().ToArray(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception,
                    "Could not read whether the owners of {Count} fired workflow(s) may view the firing devices; those fires are dropped.",
                    batch.Count);
                foreach (var (_, _, answer) in batch)
                    answer.TrySetResult(OwnerDeviceAnswer.Unknown);
                continue;
            }

            foreach (var (workflowId, deviceId, answer) in batch)
                answer.TrySetResult(visible.Contains((workflowId, deviceId)) ? OwnerDeviceAnswer.MayView : OwnerDeviceAnswer.MayNotView);
        }
    }

    private async Task<IReadOnlySet<(Guid WorkflowId, Guid DeviceId)>> VisibleAsync(
        IReadOnlyCollection<(Guid WorkflowId, Guid DeviceId)> pairs, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var workflowIds = pairs.Select(pair => pair.WorkflowId).Distinct().ToArray();
        var owners = await scope.ServiceProvider.GetRequiredService<WorkflowDbContext>().Workflows
            .AsNoTracking()
            .Where(workflow => workflowIds.Contains(workflow.Id))
            .ToDictionaryAsync(workflow => workflow.Id, workflow => workflow.CreatedByUserId, cancellationToken)
            .ConfigureAwait(false);
        var owned = pairs.Where(pair => owners.ContainsKey(pair.WorkflowId)).ToArray();
        var viewers = await scope.ServiceProvider.GetRequiredService<IAuthorizationService>()
            .FilterViewersAsync(owned.Select(pair => new DeviceViewer(owners[pair.WorkflowId], pair.DeviceId)).Distinct().ToArray(), cancellationToken)
            .ConfigureAwait(false);
        return owned.Where(pair => viewers.Contains(new DeviceViewer(owners[pair.WorkflowId], pair.DeviceId))).ToHashSet();
    }
}
