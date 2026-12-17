using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal sealed partial class SupervisorCore(IInstanceControl control, ISupervisorStore store, TimeProvider clock, string poolBuild, ILogger logger)
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private readonly Dictionary<Guid, InstanceEntry> entries = [];
    private readonly Dictionary<Guid, List<Waiter>> waiters = [];
    private readonly SemaphoreSlim writes = new(1, 1);
    private readonly Lock gate = new();

    private long generation;
    private SupervisorState written = new();
    private bool closed;

    public void Resume(SupervisorState persisted)
    {
        lock (gate)
        {
            generation = persisted.Generation;
            written = persisted;
            foreach (var instance in persisted.Instances)
            {
                entries[instance.InstanceId] = SupervisorSnapshots.Resume(instance);
            }

            Sweep(clock.GetUtcNow());
        }
    }

    public async Task<PoolObserved> EnsureAsync(DesiredInstances desired)
    {
        if (!Reconcile(desired))
        {
            return Observed();
        }

        await PersistAsync().ConfigureAwait(true);
        return Observed();
    }

    private bool Reconcile(DesiredInstances desired)
    {
        lock (gate)
        {
            if (desired.Generation < generation)
            {
                LogStaleSet(logger, desired.Generation, generation);
                return false;
            }

            var now = clock.GetUtcNow();
            if (desired.Generation > generation)
            {
                generation = desired.Generation;
                Adopt(desired, now);
            }
            else
            {
                Sweep(now);
            }

            return true;
        }
    }

    public async Task<OperatorAnswer> OperateAsync(Guid instanceId, InstanceOperation operation)
    {
        var (refusal, waiter) = Begin(instanceId, operation);
        if (refusal is not null)
        {
            return refusal;
        }

        await PersistQuietlyAsync().ConfigureAwait(true);
        return await waiter!.Completion.Task.ConfigureAwait(true);
    }

    private (OperatorAnswer.Refused? Refusal, Waiter? Waiter) Begin(Guid instanceId, InstanceOperation operation)
    {
        lock (gate)
        {
            if (InstanceMachine.Refusal(instanceId, entries.GetValueOrDefault(instanceId), operation) is { } refusal)
            {
                return (refusal, null);
            }

            var waiter = new Waiter(InstanceMachine.GoalOf(operation));
            if (!waiters.TryGetValue(instanceId, out var pending))
            {
                waiters[instanceId] = pending = [];
            }

            pending.Add(waiter);
            Apply(instanceId, InstanceMachine.EventOf(operation), clock.GetUtcNow());
            return (null, waiter);
        }
    }

    public PoolObserved Observed()
    {
        lock (gate)
        {
            return new PoolObserved(
                generation,
                poolBuild,
                [.. entries.OrderBy(pair => pair.Key).Select(pair => new ObservedInstance(pair.Key, InstanceMachine.IncarnationOf(pair.Value), InstanceMachine.Observe(pair.Value), []))]);
        }
    }

    public void Close()
    {
        lock (gate)
        {
            closed = true;
            var refusal = new OperatorAnswer.Refused(OperatorCodes.NotRunning, "The pool supervisor was deactivated before the operation finished.");
            foreach (var waiter in waiters.Values.SelectMany(list => list).ToList())
            {
                waiter.Completion.TrySetResult(refusal);
            }

            waiters.Clear();
        }
    }

    private void Adopt(DesiredInstances desired, DateTimeOffset now)
    {
        var listed = desired.Instances.ToDictionary(instance => instance.InstanceId, instance => instance.Build);
        foreach (var (instanceId, build) in listed)
        {
            Apply(instanceId, new InstanceEvent.Desire(build), now);
        }

        foreach (var instanceId in entries.Keys.Where(known => !listed.ContainsKey(known)).ToList())
        {
            Apply(instanceId, new InstanceEvent.Dismiss(), now);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        foreach (var instanceId in entries.Keys.ToList())
        {
            Apply(instanceId, new InstanceEvent.Sweep(), now);
        }
    }

    private void Apply(Guid instanceId, InstanceEvent @event, DateTimeOffset now)
    {
        var step = InstanceMachine.Transition(entries.GetValueOrDefault(instanceId), @event, now);
        if (step.Entry is { } entry)
        {
            entries[instanceId] = entry;
        }
        else
        {
            entries.Remove(instanceId);
        }

        foreach (var effect in step.Effects)
        {
            _ = RunAsync(instanceId, effect);
        }

        Settle(instanceId);
    }

    private async Task RunAsync(Guid instanceId, InstanceEffect effect)
    {
        await Task.Yield();
        var settled = await ExecuteAsync(instanceId, effect).ConfigureAwait(true);
        lock (gate)
        {
            if (closed)
            {
                return;
            }

            Apply(instanceId, settled, clock.GetUtcNow());
        }

        await PersistQuietlyAsync().ConfigureAwait(true);
    }

    private async Task<InstanceEvent> ExecuteAsync(Guid instanceId, InstanceEffect effect)
    {
        try
        {
            return effect switch
            {
                InstanceEffect.Start start => new InstanceEvent.StartSettled(await control.StartAsync(instanceId, start.Build).ConfigureAwait(true)),
                InstanceEffect.Reload reload => new InstanceEvent.StartSettled(await control.ReloadAsync(instanceId, reload.Build).ConfigureAwait(true)),
                InstanceEffect.Stop => StopSettled(await control.StopAsync(instanceId).ConfigureAwait(true)),
                _ => throw new InvalidOperationException($"The instance effect {effect.GetType().Name} is not a known case."),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogLifecycleFailed(logger, exception, instanceId, effect.GetType().Name);
            var fault = FaultOf(exception);
            return effect is InstanceEffect.Stop ? new InstanceEvent.StopSettled(fault) : new InstanceEvent.StartSettled(new InstanceState.Failed(fault));
        }
    }

    private static InstanceEvent StopSettled(InstanceState result) => result switch
    {
        InstanceState.Stopped => new InstanceEvent.StopSettled(null),
        InstanceState.Failed failed => new InstanceEvent.StopSettled(failed.Fault),
        _ => new InstanceEvent.StopSettled(new Fault(InstanceFaults.StopFailed, $"The instance answered {result.GetType().Name} to a stop.", NoData)),
    };

    private static Fault FaultOf(Exception exception) => exception switch
    {
        TimeoutException => new Fault(InstanceFaults.LifecycleTimeout, $"The instance did not answer a lifecycle call within {SupervisorTimings.LifecycleBudget}.", NoData),
        _ => new Fault(InstanceFaults.StartFailed, $"The lifecycle call failed: {exception.GetType().Name}.", NoData),
    };

    private void Settle(Guid instanceId)
    {
        if (!waiters.TryGetValue(instanceId, out var pending))
        {
            return;
        }

        var entry = entries.GetValueOrDefault(instanceId);
        foreach (var waiter in pending.ToList())
        {
            if (InstanceMachine.Judge(instanceId, waiter.Goal, entry) is { } answer)
            {
                pending.Remove(waiter);
                waiter.Completion.TrySetResult(answer);
            }
        }

        if (pending.Count == 0)
        {
            waiters.Remove(instanceId);
        }
    }

    private async Task PersistQuietlyAsync()
    {
        try
        {
            await PersistAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogNotPersisted(logger, exception);
        }
    }

    private async Task PersistAsync()
    {
        await writes.WaitAsync().ConfigureAwait(true);
        try
        {
            var snapshot = Snapshot();
            if (snapshot is null || snapshot.Matches(written))
            {
                return;
            }

            await store.WriteAsync(snapshot).ConfigureAwait(true);
            written = snapshot;
        }
        finally
        {
            writes.Release();
        }
    }

    private SupervisorState? Snapshot()
    {
        lock (gate)
        {
            return closed ? null : SupervisorSnapshots.Of(generation, entries);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "A desired set of generation {Generation} was ignored; the supervisor holds generation {Held}.")]
    private static partial void LogStaleSet(ILogger logger, long generation, long held);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A lifecycle call ({Effect}) of the instance {InstanceId} failed.")]
    private static partial void LogLifecycleFailed(ILogger logger, Exception exception, Guid instanceId, string effect);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor state could not be stored; the next change stores it again.")]
    private static partial void LogNotPersisted(ILogger logger, Exception exception);

    private sealed record Waiter(OperatorGoal Goal)
    {
        public TaskCompletionSource<OperatorAnswer> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
