using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal sealed record Migration(Guid InstanceId, long Incarnation, Func<Task> Ask);

internal sealed partial class SupervisorCore(IInstanceControl control, ISupervisorStore store, TimeProvider clock, string poolBuild, ILogger logger)
{
    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private static readonly OperatorAnswer.Refused Deactivated = new(
        OperatorCodes.Unconfirmed,
        "The pool supervisor was deactivated before the operation finished; whether it takes effect is not known, and the next activation carries on from the stored state.");

    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, List<Waiter>> waiters = [];

    private Dictionary<Guid, InstanceEntry> entries = [];
    private Guid lineage;
    private long epoch;
    private long sequence;
    private SupervisorState written = new();
    private bool closed;
    private Task asking = Task.CompletedTask;

    public bool MovesUnderWay
    {
        get
        {
            lock (gate)
            {
                return !asking.IsCompleted || entries.Values.Any(entry => entry.Phase is InstancePhase.Starting { Moved: true } or InstancePhase.Confirming { Moved: true });
            }
        }
    }

    public async Task ResumeAsync(SupervisorState persisted)
    {
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            var now = clock.GetUtcNow();
            var draft = new Draft(persisted.Instances.ToDictionary(instance => instance.InstanceId, instance => SupervisorSnapshots.Resume(instance, now)));
            written = persisted;
            lineage = persisted.Lineage == Guid.Empty ? Guid.NewGuid() : persisted.Lineage;
            epoch = persisted.Epoch + 1;
            WarnUnfinishedStarts(persisted);
            draft.Sweep(now);
            await CommitAsync(draft, strict: true).ConfigureAwait(true);
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<PoolObserved> EnsureAsync(DesiredInstances desired)
    {
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
            draft.Adopt(desired, clock.GetUtcNow());
            await CommitAsync(draft, strict: true).ConfigureAwait(true);
            return Observed();
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task SweepAsync()
    {
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
            draft.Sweep(clock.GetUtcNow());
            await CommitAsync(draft, strict: true).ConfigureAwait(true);
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<OperatorAnswer> OperateAsync(Guid instanceId, InstanceOperation operation)
    {
        Waiter waiter;
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            if (InstanceMachine.Refusal(instanceId, entries.GetValueOrDefault(instanceId), operation) is { } refusal)
            {
                return refusal;
            }

            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
            draft.Apply(instanceId, InstanceMachine.EventOf(operation), clock.GetUtcNow());
            if (await CommitAsync(draft, strict: true).ConfigureAwait(true) == Commit.Closed)
            {
                return Deactivated;
            }

            waiter = new Waiter(InstanceMachine.GoalOf(operation));
            lock (gate)
            {
                if (!waiters.TryGetValue(instanceId, out var pending))
                {
                    waiters[instanceId] = pending = [];
                }

                pending.Add(waiter);
                Settle(instanceId);
            }
        }
        finally
        {
            mutation.Release();
        }

        return await waiter.Completion.Task.ConfigureAwait(true);
    }

    public async Task<SpreadAnswer> MoveAsync(IReadOnlyList<Migration> migrations, CancellationToken bound)
    {
        var asked = migrations.Select(AskAsync).ToList();
        lock (gate)
        {
            asking = Task.WhenAll(asked);
        }

        await asking.WaitAsync(bound).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        var unanswered = asked.Count(task => !task.IsCompleted);
        if (unanswered > 0)
        {
            LogMovesUnanswered(logger, unanswered);
        }

        var moved = asked.Count(task => task.IsCompletedSuccessfully && task.Result);
        return moved == 0 && unanswered > 0 ? new SpreadAnswer.Unanswered() : new SpreadAnswer.Moving(moved);
    }

    public PoolObserved Observed()
    {
        lock (gate)
        {
            return new PoolObserved(
                poolBuild,
                [.. entries.OrderBy(pair => pair.Key).Select(pair => new ObservedInstance(
                    pair.Key, InstanceMachine.IncarnationOf(pair.Value), InstanceMachine.Observe(pair.Value), InstanceMachine.FailuresOf(pair.Value)))],
                new ObservationStamp(lineage, epoch, sequence));
        }
    }

    public void Close()
    {
        lock (gate)
        {
            closed = true;
            foreach (var waiter in waiters.Values.SelectMany(list => list).ToList())
            {
                waiter.Completion.TrySetResult(Deactivated);
            }

            waiters.Clear();
        }
    }

    public async Task EndedAsync(Guid instanceId, long incarnation, Fault fault)
    {
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
            draft.Apply(instanceId, new InstanceEvent.Ended(incarnation, fault), clock.GetUtcNow());
            await CommitAsync(draft, strict: false).ConfigureAwait(true);
        }
        finally
        {
            mutation.Release();
        }
    }

    private async Task<bool> AskAsync(Migration migration)
    {
        try
        {
            await migration.Ask().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNotMoved(logger, exception, migration.InstanceId);
            return false;
        }

        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!closed)
            {
                var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
                draft.Apply(migration.InstanceId, new InstanceEvent.Moved(migration.Incarnation), clock.GetUtcNow());
                await CommitAsync(draft, strict: false).ConfigureAwait(true);
            }
        }
        finally
        {
            mutation.Release();
        }

        return true;
    }

    private void WarnUnfinishedStarts(SupervisorState persisted)
    {
        var starting = persisted.Instances
            .Where(instance => instance.Phase == PersistedPhase.Starting)
            .Select(instance => $"{instance.InstanceId} ({instance.Build.PluginTypeId})")
            .ToList();
        if (starting.Count > 0)
        {
            LogResumedStarting(logger, string.Join(", ", starting));
        }
    }

    private async Task<Commit> CommitAsync(Draft draft, bool strict)
    {
        var snapshot = SupervisorSnapshots.Of(lineage, epoch, draft.Entries);
        if (strict)
        {
            await WriteAsync(snapshot).ConfigureAwait(true);
        }

        lock (gate)
        {
            if (closed)
            {
                return Commit.Closed;
            }

            entries = draft.Entries;
            sequence++;
            foreach (var instanceId in waiters.Keys.ToList())
            {
                Settle(instanceId);
            }
        }

        if (!strict)
        {
            await WriteQuietlyAsync(snapshot).ConfigureAwait(true);
        }

        foreach (var (instanceId, effect) in draft.Effects)
        {
            _ = RunAsync(instanceId, effect);
        }

        return Commit.Applied;
    }

    private async Task WriteAsync(SupervisorState snapshot)
    {
        if (snapshot.Matches(written))
        {
            return;
        }

        await store.WriteAsync(snapshot).ConfigureAwait(true);
        written = snapshot;
    }

    private async Task WriteQuietlyAsync(SupervisorState snapshot)
    {
        try
        {
            await WriteAsync(snapshot).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogNotPersisted(logger, exception);
        }
    }

    private async Task RunAsync(Guid instanceId, InstanceEffect effect)
    {
        await Task.Yield();
        var settled = await ExecuteAsync(instanceId, effect).ConfigureAwait(true);
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            if (closed)
            {
                return;
            }

            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries));
            draft.Apply(instanceId, settled, clock.GetUtcNow());
            await CommitAsync(draft, strict: false).ConfigureAwait(true);
        }
        finally
        {
            mutation.Release();
        }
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
        catch (Exception exception)
        {
            LogLifecycleFailed(logger, exception, instanceId, effect.GetType().Name);
            return effect is InstanceEffect.Stop
                ? new InstanceEvent.StopSettled(new Fault(InstanceFaults.StopFailed, $"The stop call failed: {exception.GetType().Name}.", NoData))
                : new InstanceEvent.StartSettled(new InstanceState.Failed(UnconfirmedFault(exception)));
        }
    }

    private static InstanceEvent StopSettled(InstanceState result) => result switch
    {
        InstanceState.Stopped => new InstanceEvent.StopSettled(null),
        InstanceState.Failed failed => new InstanceEvent.StopSettled(failed.Fault),
        _ => new InstanceEvent.StopSettled(new Fault(InstanceFaults.StopFailed, $"The instance answered {result.GetType().Name} to a stop.", NoData)),
    };

    private static Fault UnconfirmedFault(Exception exception) => exception switch
    {
        TimeoutException => new Fault(InstanceFaults.LifecycleTimeout, $"The instance did not answer a lifecycle call within {SupervisorTimings.LifecycleBudget}.", NoData),
        _ => new Fault(InstanceFaults.LifecycleUnconfirmed, $"The lifecycle call was not confirmed: {exception.GetType().Name}.", NoData),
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
            if (InstanceMachine.Judge(instanceId, waiter.Goal, entry) is Verdict.Answered answered)
            {
                pending.Remove(waiter);
                waiter.Completion.TrySetResult(answered.Answer);
            }
        }

        if (pending.Count == 0)
        {
            waiters.Remove(instanceId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor resumed with plugin instances whose start had not finished: {Instances}. If the pool process ended by itself, the start of one of them may have ended it; disable that instance if it happens again.")]
    private static partial void LogResumedStarting(ILogger logger, string instances);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A lifecycle call ({Effect}) of the instance {InstanceId} failed.")]
    private static partial void LogLifecycleFailed(ILogger logger, Exception exception, Guid instanceId, string effect);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The supervisor state could not be stored; the next change stores it again.")]
    private static partial void LogNotPersisted(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The plugin instance {InstanceId} could not be asked to move to another replica; it may stay where it is.")]
    private static partial void LogNotMoved(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} requests to move a plugin instance were not answered in time; they are not counted, and a move that is answered later is still followed.")]
    private static partial void LogMovesUnanswered(ILogger logger, int count);

    private enum Commit
    {
        Applied,
        Closed,
    }

    private sealed record Waiter(OperatorGoal Goal)
    {
        public TaskCompletionSource<OperatorAnswer> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Draft(Dictionary<Guid, InstanceEntry> entries)
    {
        public Dictionary<Guid, InstanceEntry> Entries { get; } = entries;

        public List<(Guid InstanceId, InstanceEffect Effect)> Effects { get; } = [];

        public void Adopt(DesiredInstances desired, DateTimeOffset now)
        {
            var listed = desired.Instances.ToDictionary(instance => instance.InstanceId, instance => instance.Build);
            foreach (var (instanceId, build) in listed)
            {
                Apply(instanceId, new InstanceEvent.Desire(build), now);
            }

            var unready = desired.Unready.ToHashSet();
            foreach (var instanceId in Entries.Keys.Where(known => !listed.ContainsKey(known)).ToList())
            {
                Apply(instanceId, unready.Contains(instanceId) ? new InstanceEvent.Sweep() : new InstanceEvent.Dismiss(), now);
            }
        }

        public void Sweep(DateTimeOffset now)
        {
            foreach (var instanceId in Entries.Keys.ToList())
            {
                Apply(instanceId, new InstanceEvent.Sweep(), now);
            }
        }

        public void Apply(Guid instanceId, InstanceEvent @event, DateTimeOffset now)
        {
            var step = InstanceMachine.Transition(Entries.GetValueOrDefault(instanceId), @event, now);
            if (step.Entry is { } entry)
            {
                Entries[instanceId] = entry;
            }
            else
            {
                Entries.Remove(instanceId);
            }

            Effects.AddRange(step.Effects.Select(effect => (instanceId, effect)));
        }
    }
}
