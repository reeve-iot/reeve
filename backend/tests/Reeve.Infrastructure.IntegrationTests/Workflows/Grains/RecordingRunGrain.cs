using System.Collections.Concurrent;
using System.Threading.Channels;
using Orleans;
using Reeve.Infrastructure.Workflows.Grains;

namespace Reeve.Infrastructure.IntegrationTests.Workflows.Grains;

internal sealed class RunSignals
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, Channel<bool>> runs = new();
    private readonly ConcurrentDictionary<Guid, Channel<bool>> cancels = new();
    private readonly ConcurrentDictionary<Guid, bool> failingCancels = new();

    public Task NextRunAsync(Guid executionId) => Next(runs, executionId);

    public Task NextCancelAsync(Guid executionId) => Next(cancels, executionId);

    public void FailCancelOf(Guid executionId) => failingCancels[executionId] = true;

    public void Ran(Guid executionId) => Of(runs, executionId).Writer.TryWrite(true);

    public void Cancelled(Guid executionId)
    {
        Of(cancels, executionId).Writer.TryWrite(true);
        if (failingCancels.ContainsKey(executionId))
        {
            throw new InvalidOperationException("The run grain refused the cancel.");
        }
    }

    private static Task Next(ConcurrentDictionary<Guid, Channel<bool>> signals, Guid executionId) =>
        Of(signals, executionId).Reader.ReadAsync().AsTask().WaitAsync(Generous);

    private static Channel<bool> Of(ConcurrentDictionary<Guid, Channel<bool>> signals, Guid executionId) =>
        signals.GetOrAdd(executionId, _ => Channel.CreateUnbounded<bool>());
}

internal sealed class RecordingRunGrain(RunSignals signals) : Grain, IWorkflowRunGrain
{
    public Task Run()
    {
        signals.Ran(this.GetPrimaryKey());
        return Task.CompletedTask;
    }

    public Task Cancel()
    {
        signals.Cancelled(this.GetPrimaryKey());
        return Task.CompletedTask;
    }

    public Task<WorkflowRunSettling> Settled(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<WorkflowRunEnding?> Ended() => throw new NotSupportedException();

    public Task Deliver(WorkflowRunDelivery delivery) => Task.CompletedTask;

    public Task HandBack(WorkflowRunHandBack handBack) => Task.CompletedTask;

    public Task<WorkflowRunDebugAnswer> Debug(WorkflowRunDebugCommand command) => throw new NotSupportedException();

    public Task SetBreakpoints(string[] nodeIds) => throw new NotSupportedException();
}
