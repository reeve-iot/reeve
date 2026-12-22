using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Grains.Supervision;

namespace Reeve.PluginHost.Supervision;

internal sealed record Migration(Guid InstanceId, long Incarnation, Func<Task> Ask);

internal sealed partial class SupervisorCore(IInstanceControl control, ISupervisorStore store, TimeProvider clock, string poolBuild, ILogger logger)
{
    private const int MaxWarnedPairs = 64;

    private static readonly IReadOnlyDictionary<string, string> NoData = new Dictionary<string, string>();

    private static readonly OperatorAnswer.Refused Deactivated = new(
        OperatorCodes.Unconfirmed,
        "The pool supervisor was deactivated before the operation finished; whether it takes effect is not known, and the next activation carries on from the stored state.");

    private readonly SemaphoreSlim mutation = new(1, 1);
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, List<Waiter>> waiters = [];
    private readonly HashSet<(long Held, long Incoming)> staleWarned = [];

    private Dictionary<Guid, InstanceEntry> entries = [];
    private Guid lineage;
    private long epoch;
    private long generation;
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
            var draft = new Draft(persisted.Instances.ToDictionary(instance => instance.InstanceId, SupervisorSnapshots.Resume), persisted.Generation);
            written = persisted;
            lineage = persisted.Lineage == Guid.Empty ? Guid.NewGuid() : persisted.Lineage;
            epoch = persisted.Epoch + 1;
            draft.Sweep(clock.GetUtcNow());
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
            if (desired.Generation < generation)
            {
                WarnStale(desired.Generation);
                return Observed();
            }

            var reached = desired.Unready.Count == 0 ? desired.Generation : desired.Generation - 1;
            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries), Math.Max(generation, reached));
            var now = clock.GetUtcNow();
            if (desired.Generation > generation)
            {
                draft.Adopt(desired, now);
            }
            else
            {
                draft.AddMissing(desired, now);
                draft.Sweep(now);
            }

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
            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries), generation);
            draft.Sweep(clock.GetUtcNow());
            await CommitAsync(draft, strict: true).ConfigureAwait(true);
        }
        finally
        {
            mutation.Release();
        }
    }

    public async Task<OperatorAnswer> OperateAsync(Guid instanceId, InstanceOperation operation, long operatorGeneration)
    {
        Waiter waiter;
        await mutation.WaitAsync().ConfigureAwait(true);
        try
        {
            if (operation is not InstanceOperation.Reload && operatorGeneration < generation)
            {
                return new OperatorAnswer.Stale(generation);
            }

            if (InstanceMachine.Refusal(instanceId, entries.GetValueOrDefault(instanceId), operation) is { } refusal)
            {
                return refusal;
            }

            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries), generation);
            draft.Apply(instanceId, InstanceMachine.EventOf(operation, operatorGeneration), clock.GetUtcNow());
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
                generation,
                poolBuild,
                [.. entries.OrderBy(pair => pair.Key).Select(pair => new ObservedInstance(pair.Key, InstanceMachine.IncarnationOf(pair.Value), InstanceMachine.Observe(pair.Value)))],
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
                var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries), generation);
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

    private void WarnStale(long incoming)
    {
        var pair = (generation, incoming);
        bool first;
        lock (gate)
        {
            first = staleWarned.Add(pair);
            if (staleWarned.Count > MaxWarnedPairs)
            {
                staleWarned.Clear();
                staleWarned.Add(pair);
            }
        }

        if (first)
        {
            LogStaleSet(logger, incoming, pair.generation);
        }
    }

    private async Task<Commit> CommitAsync(Draft draft, bool strict)
    {
        var snapshot = SupervisorSnapshots.Of(lineage, epoch, draft.Generation, draft.Entries);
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
            generation = draft.Generation;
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

            var draft = new Draft(new Dictionary<Guid, InstanceEntry>(entries), generation);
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
                InstanceEffect.Start start => new InstanceEvent.StartSettled(await control.StartAsync(instanceId, start.Build, start.Generation).ConfigureAwait(true)),
                InstanceEffect.Reload reload => new InstanceEvent.StartSettled(await control.ReloadAsync(instanceId, reload.Build, reload.Generation).ConfigureAwait(true)),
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "A desired set of generation {Generation} was ignored; the supervisor holds generation {Held}. If the application database was restored while the cluster store was kept, drop the schema 'cluster' (or empty the cluster database).")]
    private static partial void LogStaleSet(ILogger logger, long generation, long held);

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

    private sealed class Draft(Dictionary<Guid, InstanceEntry> entries, long generation)
    {
        public Dictionary<Guid, InstanceEntry> Entries { get; } = entries;

        public long Generation { get; } = generation;

        public List<(Guid InstanceId, InstanceEffect Effect)> Effects { get; } = [];

        public void Adopt(DesiredInstances desired, DateTimeOffset now)
        {
            var listed = desired.Instances.ToDictionary(instance => instance.InstanceId, instance => instance.Build);
            foreach (var (instanceId, build) in listed)
            {
                Apply(instanceId, new InstanceEvent.Desire(build, desired.Generation), now);
            }

            foreach (var instanceId in Entries.Keys.Where(known => !listed.ContainsKey(known) && !desired.Unready.Contains(known)).ToList())
            {
                Apply(instanceId, new InstanceEvent.Dismiss(), now);
            }
        }

        public void AddMissing(DesiredInstances desired, DateTimeOffset now)
        {
            foreach (var instance in desired.Instances.Where(instance => !Entries.ContainsKey(instance.InstanceId)))
            {
                Apply(instance.InstanceId, new InstanceEvent.Desire(instance.Build, desired.Generation), now);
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
