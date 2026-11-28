using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Cluster;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Cluster.Ask;

public sealed class ReeveMemberAskDispatcher : IAskHandler, IHostedLifecycleService, IDisposable
{
    private readonly ReplicaProcessIdentity identity;
    private readonly ReplicaRelayEnvelope envelope;
    private readonly ILogger<ReeveMemberAskDispatcher> logger;

    [SingleNodeState("The handlers this process serves. A request reaches this process through the cluster library's member ask.")]
    private readonly ConcurrentDictionary<string, Func<string, CancellationToken, Task<string>>> handlers = new(StringComparer.Ordinal);

    private readonly object gate = new();
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stoppedServing = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource processExit = new();
    private int serving;
    private bool stopping;
    private int stopRequested;
    private int disposed;

    public ReeveMemberAskDispatcher(
        ReplicaProcessIdentity identity,
        ReplicaRelayEnvelope envelope,
        IOptions<HostOptions> hostOptions,
        ILogger<ReeveMemberAskDispatcher> logger)
    {
        this.identity = identity;
        this.envelope = envelope;
        this.logger = logger;
        StopBudget = hostOptions.Value.ShutdownTimeout / 2;
    }

    public bool IsStopping
    {
        get
        {
            lock (gate)
                return stopping;
        }
    }

    internal TimeSpan StopBudget { get; }

    private TimeSpan DrainBudget => StopBudget / 2;

    private TimeSpan CancelGrace => StopBudget / 8;

    public IDisposable Handle(string kind, Func<string, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (!handlers.TryAdd(kind, handler))
            throw new InvalidOperationException($"Replica requests of kind '{kind}' already have a handler.");
        return new Registration(this, kind, handler);
    }

    public async Task<ReadOnlyMemory<byte>> HandleAsync(AskRequest request, CancellationToken cancellationToken)
    {
        if (envelope.OpenRequest(request.Payload) is not { } opened)
        {
            logger.LogWarning("A replica request did not open with this replica's key ring.");
            return Answer(Guid.Empty, ReplicaRelayStatus.Failed);
        }

        if (opened.ExpectedProcess is { } expected && expected != identity.Local.ProcessId)
            return Answer(opened.Id, ReplicaRelayStatus.Gone);

        Func<string, CancellationToken, Task<string>>? handler;
        lock (gate)
        {
            if (stopping || !handlers.TryGetValue(opened.Type, out handler))
                return Answer(opened.Id, ReplicaRelayStatus.Busy);
            serving++;
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, processExit.Token);
            var body = await handler(opened.Body, linked.Token).ConfigureAwait(false);
            return envelope.SealAnswer(new ReplicaRelayAnswer(opened.Id, ReplicaRelayStatus.Ok, body));
        }
        catch (Exception ex)
        {
            if (cancellationToken.IsCancellationRequested || processExit.IsCancellationRequested)
                logger.LogWarning(ex, "Replica request {RequestId} of kind {Kind} was cancelled.", opened.Id, opened.Type);
            else
                logger.LogError(ex, "Replica request {RequestId} of kind {Kind} failed on this process.", opened.Id, opened.Type);
            return Answer(opened.Id, ReplicaRelayStatus.Failed);
        }
        finally
        {
            lock (gate)
            {
                serving--;
                if (stopping && serving == 0)
                    drained.TrySetResult();
            }
        }
    }

    private ReadOnlyMemory<byte> Answer(Guid requestId, ReplicaRelayStatus status)
    {
        try
        {
            return envelope.SealAnswer(new ReplicaRelayAnswer(requestId, status, null));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {Status} answer to replica request {RequestId} could not be sealed.", status, requestId);
            return ReadOnlyMemory<byte>.Empty;
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => StopServingAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => StopServingAsync(cancellationToken);

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
            return;
        processExit.Cancel();
        processExit.Dispose();
    }

    private async Task StopServingAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref stopRequested, 1) == 1)
        {
            await stoppedServing.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await DrainAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            stoppedServing.TrySetResult();
        }
    }

    private async Task DrainAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            stopping = true;
            if (serving == 0)
                drained.TrySetResult();
        }

        if (await DrainedWithinAsync(DrainBudget, cancellationToken).ConfigureAwait(false))
            return;

        _ = processExit.CancelAsync().ContinueWith(
            t => logger.LogWarning(t.Exception, "A replica request's cancellation callback failed."),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        await DrainedWithinAsync(CancelGrace, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> DrainedWithinAsync(TimeSpan budget, CancellationToken cancellationToken)
    {
        try
        {
            await drained.Task.WaitAsync(budget, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class Registration(
        ReeveMemberAskDispatcher owner, string kind, Func<string, CancellationToken, Task<string>> handler) : IDisposable
    {
        public void Dispose() =>
            owner.handlers.TryRemove(new KeyValuePair<string, Func<string, CancellationToken, Task<string>>>(kind, handler));
    }
}
