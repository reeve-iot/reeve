using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledTriggerPlugin(
    PooledPartsOwner owner,
    string triggerTypeId,
    IReadOnlyDictionary<string, string> config,
    PooledTriggerServices services) : ITriggerPlugin, ILosableTrigger
{
    private readonly Lock gate = new();
    private readonly TaskCompletionSource disposal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PooledScope? scope;
    private PooledBinding? binding;
    private PooledTriggerArm? arm;
    private CancellationTokenRegistration endedRegistration;
    private int started;
    private int retired;
    private int lost;
    private int disposalStarted;

    public bool IsLost => Volatile.Read(ref lost) != 0 || (Volatile.Read(ref retired) == 0 && scope is { IsRunning: false });

    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("The trigger was started already.");
        }

        var poolId = PoolOf() ?? throw PooledCallFailures.TypeUnplaced(owner.PluginTypeId);
        if (services.Replicas.TryGetLocal(poolId) is null)
        {
            services.Arms.AwaitReplica(poolId);
            throw await services.Refusals.ForPooledTypeAsync(owner.PluginTypeId, poolId, cancellationToken).ConfigureAwait(false) is { } refusal
                ? PooledCallFailures.NotPoolHost(refusal)
                : services.Failures.PoolNotRunning(poolId);
        }

        var triggerId = TriggerIdOf(config);
        var logger = services.Loggers.CreateLogger($"WorkflowTrigger.{owner.PluginTypeId}");
        PooledScope opened;
        try
        {
            opened = await services.Scopes
                .OpenAsync(owner.ScopeRequest(triggerId, new PooledTriggerHostServices(triggerId, logger)), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded || PooledCallFailures.IsNotPoolHost(exception))
        {
            AwaitReplica();
            throw;
        }
        catch (PooledPluginCallException exception) when (PooledCallFailures.MetNoPoolAtOpen(exception))
        {
            AwaitReplica();
            throw services.Failures.PoolNotRunning(poolId);
        }

        scope = opened;
        var bound = services.Bindings.Find(opened.BindingId, opened.ReplicaId);
        if (bound is null)
        {
            AwaitReplica();
            ObserveDisposal();
            throw services.Failures.PoolNotRunning(opened.PoolId);
        }

        lock (gate)
        {
            binding = bound;
            arm = services.Arms.Add(bound, context);
            endedRegistration = opened.Ended.Register(OnEnded);
        }

        try
        {
            await opened.CallAsync(
                TriggerTargets.Arm,
                new TriggerArmRequest(triggerTypeId, context.OwnerId, config),
                PoolPluginJson.Default.TriggerArmRequest,
                PoolProtocolJson.Default.PoolEmpty,
                PoolDeadlines.Call,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Retire();
            ObserveDisposal();
            if (exception is PooledPluginCallException { Code: PoolCallCodes.SessionEnded } || !opened.IsRunning)
            {
                AwaitReplica();
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var current = scope;
        if (arm is not { } held || current is null)
        {
            return;
        }

        held.MarkStopped();
        if (!current.IsRunning)
        {
            return;
        }

        try
        {
            await current.CallAsync(
                TriggerTargets.Stop,
                new PoolEmpty(),
                PoolProtocolJson.Default.PoolEmpty,
                PoolProtocolJson.Default.PoolEmpty,
                PooledDeadlines.Over(PluginLifecycleCall.Budget),
                cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code == PoolCallCodes.SessionEnded && !current.IsRunning)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        Retire();
        return new ValueTask(StartDisposal());
    }

    private static Guid TriggerIdOf(IReadOnlyDictionary<string, string> configuration) =>
        configuration.TryGetValue(TriggerSyncRunner.ReservedTriggerIdKey, out var text) && Guid.TryParse(text, out var triggerId)
            ? triggerId
            : throw new InvalidOperationException("The trigger configuration carries no trigger id.");

    private string? PoolOf() => services.Assignments.PoolOf(owner.PluginTypeId);

    private void AwaitReplica()
    {
        if (PoolOf() is { } poolId)
        {
            services.Arms.AwaitReplica(poolId);
        }
    }

    private void OnEnded()
    {
        if (Volatile.Read(ref retired) != 0)
        {
            return;
        }

        Volatile.Write(ref lost, 1);
        AwaitReplica();
    }

    private void Retire()
    {
        Volatile.Write(ref retired, 1);
        CancellationTokenRegistration registration;
        PooledBinding? held;
        lock (gate)
        {
            registration = endedRegistration;
            endedRegistration = default;
            held = binding;
        }

        registration.Dispose();
        if (held is not null)
        {
            services.Arms.Remove(held);
        }
    }

    private void ObserveDisposal() =>
        _ = StartDisposal().ContinueWith(
            static finished => _ = finished.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private Task StartDisposal()
    {
        if (Interlocked.Exchange(ref disposalStarted, 1) == 0)
        {
            if (scope is { } current)
            {
                _ = DisposeScopeAsync(current);
            }
            else
            {
                disposal.SetResult();
            }
        }

        return disposal.Task;
    }

    private async Task DisposeScopeAsync(PooledScope current)
    {
        try
        {
            await current.DisposeAsync().ConfigureAwait(false);
            disposal.SetResult();
        }
        catch (Exception exception)
        {
            disposal.SetException(exception);
        }
    }
}
