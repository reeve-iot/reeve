using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Grains;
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

    public async Task<bool> IsLostAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref lost) != 0)
        {
            return true;
        }

        if (Volatile.Read(ref retired) != 0)
        {
            return false;
        }

        if (scope is not { } current)
        {
            return false;
        }

        if (MovedFrom(current) || await current.ProbeAsync(cancellationToken).ConfigureAwait(false) == ScopeState.Gone)
        {
            Volatile.Write(ref lost, 1);
            return true;
        }

        return false;
    }

    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            throw new InvalidOperationException("The trigger was started already.");
        }

        var triggerId = TriggerIdOf(config);
        var logger = services.Loggers.CreateLogger($"WorkflowTrigger.{owner.PluginTypeId}");
        var opened = await services.Scopes
            .OpenAsync(owner.ScopeRequest(triggerId, new PooledTriggerHostServices(triggerId, logger)) with { Kind = ScopeKind.Trigger }, cancellationToken)
            .ConfigureAwait(false);
        scope = opened;
        var bound = services.Bindings.Find(opened.BindingId, opened.ReplicaId);
        if (bound is null)
        {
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
        catch
        {
            Retire();
            ObserveDisposal();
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
        if (Volatile.Read(ref lost) != 0 || !current.IsRunning)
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

    private bool MovedFrom(PooledScope current) =>
        services.Assignments.PoolOf(owner.PluginTypeId) is { } placed && !string.Equals(placed, current.PoolId, StringComparison.Ordinal);

    private void OnEnded()
    {
        if (Volatile.Read(ref retired) != 0)
        {
            return;
        }

        Volatile.Write(ref lost, 1);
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
