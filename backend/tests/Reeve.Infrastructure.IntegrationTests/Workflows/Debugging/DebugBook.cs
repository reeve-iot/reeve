using System.Collections.Concurrent;
using Orleans;
using Reeve.Application.Automations;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Reeve.Infrastructure.Workflows.Debugging;
using Reeve.Infrastructure.Workflows.Grains;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Debugging;

internal sealed record DebugNotice(Guid SessionId, string Kind, string Payload);

internal sealed class DebugBook : IWorkflowDebugNotifier, IIncomingGrainCallFilter
{
    private readonly Lock gate = new();
    private readonly List<DebugNotice> notices = [];

    public bool DetachesAreLost { get; set; }

    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> attachesReported = new();

    public Task AttachReportedAsync(Guid executionId) => AttachOf(executionId).Task.WaitAsync(WorkflowRunWorld.Generous);

    public Task Invoke(IIncomingGrainCallContext context)
    {
        if (context.InterfaceMethod.DeclaringType == typeof(IWorkflowGrain)
            && context.InterfaceMethod.Name == nameof(IWorkflowGrain.DebuggerAttached))
        {
            AttachOf((Guid)context.Request.GetArgument(0)!).TrySetResult();
        }

        return DetachesAreLost
            && context.InterfaceMethod.DeclaringType == typeof(IWorkflowDebugSessionGrain)
            && context.InterfaceMethod.Name == nameof(IWorkflowDebugSessionGrain.Detached)
                ? Task.CompletedTask
                : context.Invoke();
    }

    private TaskCompletionSource AttachOf(Guid executionId) =>
        attachesReported.GetOrAdd(executionId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public IReadOnlyList<DebugNotice> Of(Guid sessionId)
    {
        lock (gate)
        {
            return [.. notices.Where(notice => notice.SessionId == sessionId)];
        }
    }

    public async Task<IReadOnlyList<DebugNotice>> NoticedAsync(Guid sessionId, string kind, int times = 1)
    {
        await Spin.UntilAsync(
            () => Task.FromResult(Of(sessionId).Count(notice => notice.Kind == kind) >= times),
            WorkflowRunWorld.Generous,
            $"the debugger was not told '{kind}' {times} times");
        return Of(sessionId);
    }

    public Task NotifyPausedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default) =>
        Add(sessionId, "Paused", snapshotJson);

    public Task NotifyResumedAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        Add(sessionId, "Resumed", "");

    public Task NotifyCompletedAsync(Guid sessionId, string status, CancellationToken cancellationToken = default) =>
        Add(sessionId, "Completed", status);

    public Task NotifySnapshotCapturedAsync(Guid sessionId, string snapshotJson, CancellationToken cancellationToken = default) =>
        Add(sessionId, "SnapshotCaptured", snapshotJson);

    private Task Add(Guid sessionId, string kind, string payload)
    {
        lock (gate)
        {
            notices.Add(new DebugNotice(sessionId, kind, payload));
        }

        return Task.CompletedTask;
    }
}
