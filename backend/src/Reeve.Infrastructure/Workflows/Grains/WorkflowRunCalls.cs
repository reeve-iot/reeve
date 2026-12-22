using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Workflows.Grains;

internal sealed partial class WorkflowRunCalls : IDisposable
{
    public const int DeliveryCap = 256;

    private readonly TimeProvider time;
    private readonly ILogger<WorkflowRunCalls> logger;
    private readonly TimeSpan retryInterval;
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken stopped;
    private readonly Lock gate = new();

    [SingleNodeState("Holds the calls this replica has not had taken yet. A replica that stops loses them with a warning, and no other replica needs them.")]
    private readonly Dictionary<Guid, List<Call>> lanes = [];

    private bool disposed;

    public WorkflowRunCalls(TimeProvider time, IOptions<WorkflowRunGrainOptions> options, ILogger<WorkflowRunCalls> logger)
    {
        this.time = time;
        this.logger = logger;
        retryInterval = options.Value.RetryInterval;
        stopped = stopping.Token;
    }

    public void Send(IWorkflowRunGrain run, Guid executionId, Func<IWorkflowRunGrain, Task> call) =>
        Enqueue(executionId, new Call(run, call, Delivery: null));

    public void Deliver(IWorkflowRunGrain run, Guid executionId, WorkflowRunDelivery delivery) =>
        Enqueue(executionId, new Call(run, grain => grain.Deliver(delivery), delivery));

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            foreach (var (executionId, lane) in lanes)
            {
                LogCallsLost(logger, executionId, lane.Count);
            }

            lanes.Clear();
        }

        stopping.Cancel();
        stopping.Dispose();
    }

    private void Enqueue(Guid executionId, Call call)
    {
        List<Call>? started = null;
        lock (gate)
        {
            if (disposed)
            {
                LogCallsLost(logger, executionId, 1);
                return;
            }

            if (!lanes.TryGetValue(executionId, out var lane))
            {
                lane = [];
                lanes.Add(executionId, lane);
                started = lane;
            }
            else if (call.Delivery is not null && lane.Count >= DeliveryCap)
            {
                DropOldestWaitingDelivery(executionId, lane);
            }

            lane.Add(call);
        }

        if (started is not null)
        {
            using var flow = ExecutionContext.SuppressFlow();
            _ = DrainAsync(executionId, started);
        }
    }

    private void DropOldestWaitingDelivery(Guid executionId, List<Call> lane)
    {
        var oldest = lane.FindIndex(1, waiting => waiting.Delivery is not null);
        if (oldest < 0)
        {
            return;
        }

        var dropped = lane[oldest].Delivery!;
        lane.RemoveAt(oldest);
        LogDeliveryDropped(logger, executionId, dropped.Key, dropped.WaitSequence, DeliveryCap);
    }

    private async Task DrainAsync(Guid executionId, List<Call> lane)
    {
        while (true)
        {
            Call head;
            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                head = lane[0];
            }

            try
            {
                await head.Invoke(head.Run).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogCallFailed(logger, exception, executionId, retryInterval);
                try
                {
                    await Task.Delay(retryInterval, time, stopped).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            lock (gate)
            {
                if (disposed)
                {
                    return;
                }

                lane.RemoveAt(0);
                if (lane.Count == 0)
                {
                    lanes.Remove(executionId);
                    return;
                }
            }
        }
    }

    private sealed record Call(IWorkflowRunGrain Run, Func<IWorkflowRunGrain, Task> Invoke, WorkflowRunDelivery? Delivery);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A call of the workflow run {ExecutionId} was not taken; it is repeated after {RetryInterval}, and the calls behind it wait.")]
    private static partial void LogCallFailed(ILogger logger, Exception exception, Guid executionId, TimeSpan retryInterval);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The delivery {Key} at wait {WaitSequence} of the workflow run {ExecutionId} is dropped for a newer one: {Cap} calls of the run wait to be taken already.")]
    private static partial void LogDeliveryDropped(ILogger logger, Guid executionId, string key, long waitSequence, int cap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "This replica is stopping, so {Count} call(s) of the workflow run {ExecutionId} that were not confirmed as taken are lost. A lost cancel has to be sent again.")]
    private static partial void LogCallsLost(ILogger logger, Guid executionId, int count);
}
