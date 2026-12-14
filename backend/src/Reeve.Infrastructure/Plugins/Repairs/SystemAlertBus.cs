using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Cluster;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;

namespace Reeve.Infrastructure.Plugins.Repairs;

internal sealed class SystemAlertBus(
    IEnumerable<ISystemAlertSubscriber> subscribers,
    ILogger<SystemAlertBus> logger,
    IServiceProvider? serviceProvider = null,
    TimeProvider? timeProvider = null,
    IPooledAlertSubscribers? pooledSubscribers = null) : ISystemAlertBus, IAlertSubscriberGrants, IAlertSubscriberSlots, IDisposable, IAsyncDisposable
{
    private const int InitialArmAttempts = 3;
    internal static readonly TimeSpan DeliveryDrainBound = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IPooledAlertSubscribers? _pooledSubscribers = pooledSubscribers;
    private volatile SubscriberSlot[] _slots = [];
    private readonly SemaphoreSlim _buildGate = new(1, 1);

    private sealed class SubscriberSlot(PluginAlertSubscriberType entry)
    {
        private readonly System.Threading.Lock deliveryLock = new();
        private int deliveries;
        private TaskCompletionSource? drained;
        private volatile PluginAlertSubscriberType _entry = entry;
        public PluginAlertSubscriberType Entry => _entry;

        public volatile BuiltSubscriber? Current;

        public BuiltSubscriber? BeginDelivery()
        {
            lock (deliveryLock)
            {
                var current = Current;
                if (current?.Subscriber is null) return null;
                if (deliveries++ == 0)
                {
                    drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                return current;
            }
        }
        public void EndDelivery()
        {
            TaskCompletionSource? signal = null;
            lock (deliveryLock) { if (--deliveries == 0) signal = drained; }
            signal?.TrySetResult();
        }
        public Task WaitForDeliveriesAsync()
        {
            lock (deliveryLock)
            {
                if (deliveries == 0) return Task.CompletedTask;
                return drained!.Task;
            }
        }
        public BuiltSubscriber? ReplaceCurrent(BuiltSubscriber replacement)
        {
            lock (deliveryLock) { var previous = Current; Current = replacement; return previous; }
        }
        public BuiltSubscriber? ReplaceWith(PluginAlertSubscriberType replacementEntry, BuiltSubscriber replacement)
        {
            lock (deliveryLock)
            {
                var previous = Current;
                _entry = replacementEntry;
                Current = replacement;
                return previous;
            }
        }
        public BuiltSubscriber? Withdraw()
        {
            lock (deliveryLock) { var previous = Current; Current = null; return previous; }
        }
    }

    private sealed record BuiltSubscriber(ISystemAlertSubscriber? Subscriber, PluginGrantSnapshot? Grant, bool Withdrawn, IPluginHostServices? HostServices = null);

    private async Task<BuiltSubscriber> BuildOneAsync(
        IServiceProvider scoped, PluginAlertSubscriberType entry, PluginGrantSnapshot identity,
        Reeve.Cluster.IGeneration? builtOn, CancellationToken ct)
    {
        var facade = await PluginExtensionGrantScope
            .BuildForIdentityAsync(scoped, entry.OwnerPluginTypeId, identity.RepositoryId, identity.Requested,
                logger, builtOn, ct).ConfigureAwait(false);
        try { return Activate(entry, facade); }
        catch
        {
            await DisposeHostServicesAsync(facade).ConfigureAwait(false);
            throw;
        }
    }

    private BuiltSubscriber Activate(PluginAlertSubscriberType entry, IPluginHostServices facade)
    {
        if (entry.Pooled is null)
        {
            throw new InvalidOperationException("The alert subscriber entry does not belong to a plugin type that runs in a pool.");
        }

        var pooled = (_pooledSubscribers ?? throw new InvalidOperationException("The pooled alert subscribers are not available."))
            .Create(entry, facade);
        return new BuiltSubscriber(pooled, PluginGrantSnapshot.Of(facade), Withdrawn: false, facade);
    }

    private static async ValueTask DisposeHostServicesAsync(IPluginHostServices? host)
    {
        if (host is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        foreach (var slot in _slots)
        {
            await slot.WaitForDeliveriesAsync().ConfigureAwait(false);
            await DisposeBuiltAsync(slot.Current, slot.Entry).ConfigureAwait(false);
            slot.Current = null;
        }
    }

    public async Task PublishAsync(RepairsIssueRaisedEvent alert, CancellationToken ct = default)
    {
        foreach (var subscriber in subscribers)
        {
            await DeliverAsync(subscriber, alert, ct).ConfigureAwait(false);
        }

        foreach (var slot in _slots)
        {
            if (slot.BeginDelivery() is { Subscriber: { } pluginSubscriber })
            {
                try { await DeliverAsync(pluginSubscriber, alert, ct).ConfigureAwait(false); }
                finally { slot.EndDelivery(); }
            }
        }
    }

    private async Task DeliverAsync(ISystemAlertSubscriber subscriber, RepairsIssueRaisedEvent alert, CancellationToken ct)
    {
        try
        {
            await subscriber.OnAlertRaisedAsync(alert, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "SystemAlertBus: subscriber {SubscriberType} threw while handling alert {AlertCode} — suppressing to preserve raise path.",
                subscriber.GetType().Name,
                alert.Code);
        }
    }

    public IReadOnlyList<AlertSubscriberGrant> SubscriberGrants()
    {
        var slots = _slots;
        var grants = new List<AlertSubscriberGrant>(slots.Length);
        foreach (var slot in slots)
        {
            var built = slot.Current;
            if (built?.Grant is { } grant)
            {
                grants.Add(new AlertSubscriberGrant(ShortNameOf(slot.Entry.Name), grant, built.Withdrawn));
            }
        }

        return grants;
    }

    public async Task<AlertSubscriberRebuild> RebuildForGrantAsync(
        AlertSubscriberGrant seen, CancellationToken cancellationToken)
    {
        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_slots.FirstOrDefault(candidate => ReferenceEquals(candidate.Current?.Grant, seen.Grant)) is not { } slot)
            {
                return AlertSubscriberRebuild.AlreadyMoved;
            }

            try
            {
                using var scope = serviceProvider!.CreateScope();
                var guard = scope.ServiceProvider.GetService<IPluginGenerationGuard>();
                var builtOn = guard?.BeginBuild();
                var replacement = await BuildOneAsync(scope.ServiceProvider, slot.Entry, seen.Grant, builtOn, cancellationToken)
                    .ConfigureAwait(false);
                BuiltSubscriber? previous = null;
                bool Swap() { previous = slot.ReplaceCurrent(replacement); return true; }
                if (!(guard is null ? Swap() : guard.TryArm(slot.Entry.OwnerPluginTypeId, builtOn, Swap)))
                {
                    await DisposeBuiltAsync(replacement, slot.Entry).ConfigureAwait(false);
                    return AlertSubscriberRebuild.AlreadyMoved;
                }

                _ = RetireAsync(slot, previous);
                return AlertSubscriberRebuild.Rebuilt;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _ = RetireAsync(slot, slot.ReplaceCurrent(new BuiltSubscriber(null, seen.Grant, Withdrawn: true)));
                logger.LogWarning(ex,
                    "Alert subscriber '{SubscriberType}' of '{PluginTypeId}' could not be rebuilt for a permission change; withdrawn; it receives no alerts until a later pass rebuilds it.",
                    seen.SubscriberType, seen.Grant.PluginTypeId);
                return AlertSubscriberRebuild.Failed;
            }
        }
        finally
        {
            _buildGate.Release();
        }
    }

    public AlertEnqueueResult TryEnqueue(string pluginTypeId, string subscriberName, RepairsIssueRaisedEvent alert)
    {
        var slot = _slots.FirstOrDefault(candidate => IsOwnedBy(candidate.Entry, pluginTypeId) && string.Equals(candidate.Entry.Name, subscriberName, StringComparison.Ordinal));
        if (slot?.BeginDelivery() is not { Subscriber: PooledAlertSubscriber subscriber })
        {
            return AlertEnqueueResult.NoSlot;
        }

        try
        {
            return subscriber.TryQueue(alert, forwarded: true) switch
            {
                AlertQueueResult.Queued => AlertEnqueueResult.Queued,
                AlertQueueResult.Full => AlertEnqueueResult.Full,
                _ => AlertEnqueueResult.NoSlot,
            };
        }
        finally
        {
            slot.EndDelivery();
        }
    }

    public bool HoldsSlotsOf(string pluginTypeId) =>
        _slots.Any(slot => IsOwnedBy(slot.Entry, pluginTypeId));

    public async Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, RegistryCommit commit,
        CancellationToken cancellationToken)
    {
        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var slots = _slots;
            var withdrawn = slots.Where(slot => IsOwnedBy(slot.Entry, pluginTypeId)).ToList();
            var plan = PlanReplacement(withdrawn, types);

            for (var attempt = 0; attempt < InitialArmAttempts; attempt++)
            {
                using var scope = serviceProvider!.CreateScope();
                var scoped = scope.ServiceProvider;
                var guard = scoped.GetService<IPluginGenerationGuard>();
                var builtOn = guard?.BeginBuild();
                var (built, failure) = await BuildPlannedAsync(scoped, plan, builtOn, pluginTypeId, cancellationToken).ConfigureAwait(false);
                if (failure is not null)
                    return failure;

                if (!commit(static () => { }))
                {
                    await DisposeAllAsync(built, plan).ConfigureAwait(false);
                    return new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Superseded);
                }

                var retiring = new List<(SubscriberSlot Slot, BuiltSubscriber? Previous)>();
                bool Apply() => ApplyReplacement(slots, plan, built, withdrawn, retiring);

                if (guard is null ? Apply() : guard.TryArm(pluginTypeId, builtOn, Apply))
                    return new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Replaced) { Retired = RetireAllAsync(retiring) };

                await DisposeAllAsync(built, plan).ConfigureAwait(false);
            }

            return new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Failed,
                "the permission grant moved each time they were built");
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private bool ApplyReplacement(
        IReadOnlyList<SubscriberSlot> slots,
        List<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)> plan,
        List<BuiltSubscriber> built,
        List<SubscriberSlot> withdrawn,
        List<(SubscriberSlot Slot, BuiltSubscriber? Previous)> retiring)
    {
        var added = new List<SubscriberSlot>();
        for (var index = 0; index < plan.Count; index++)
        {
            if (plan[index].Slot is { } slot)
                retiring.Add((slot, slot.ReplaceWith(plan[index].Type, built[index])));
            else
                added.Add(new SubscriberSlot(plan[index].Type) { Current = built[index] });
        }

        foreach (var slot in withdrawn)
            retiring.Add((slot, slot.Withdraw()));
        _slots = [.. slots.Except(withdrawn), .. added];
        return true;
    }

    private static List<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)> PlanReplacement(
        List<SubscriberSlot> withdrawn, IReadOnlyList<PluginAlertSubscriberType> types)
    {
        var plan = new List<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)>(types.Count);
        foreach (var type in types)
        {
            var match = withdrawn.FirstOrDefault(slot =>
                string.Equals(slot.Entry.Name, type.Name, StringComparison.Ordinal));
            if (match is not null)
                withdrawn.Remove(match);
            plan.Add((match, type));
        }

        return plan;
    }

    private async Task<(List<BuiltSubscriber> Built, AlertSubscriberReplacement? Failure)> BuildPlannedAsync(
        IServiceProvider scoped,
        List<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)> plan,
        Reeve.Cluster.IGeneration? builtOn,
        string pluginTypeId,
        CancellationToken cancellationToken)
    {
        var built = new List<BuiltSubscriber>(plan.Count);
        foreach (var (_, type) in plan)
        {
            try
            {
                built.Add(await BuildFreshAsync(scoped, type, builtOn, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                await DisposeAllAsync(built, plan).ConfigureAwait(false);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw;
                logger.LogWarning(ex,
                    "Plugin ISystemAlertSubscriber '{Type}' of '{Owner}' could not be built for the new version; the plugin's slots keep their subscribers.",
                    type.Name, pluginTypeId);
                return (built, new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Failed,
                    $"`{type.Name}` could not be built: {ReasonOf(ex)}"));
            }
        }

        return (built, null);
    }

    public async Task<AlertSubscriberWithdrawal> WithdrawOwnedAsync(string pluginTypeId)
    {
        await _buildGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var slots = _slots;
            var withdrawn = slots.Where(slot => IsOwnedBy(slot.Entry, pluginTypeId)).ToList();
            if (withdrawn.Count == 0)
                return new AlertSubscriberWithdrawal(0, Task.CompletedTask);

            var retiring = withdrawn.Select(slot => (slot, slot.Withdraw())).ToList();
            _slots = [.. slots.Except(withdrawn)];
            return new AlertSubscriberWithdrawal(withdrawn.Count, RetireAllAsync(retiring));
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private async Task<BuiltSubscriber> BuildFreshAsync(
        IServiceProvider scoped, PluginAlertSubscriberType entry, Reeve.Cluster.IGeneration? builtOn, CancellationToken ct)
    {
        var facade = await PluginExtensionGrantScope
            .BuildAsync(scoped, entry.OwnerPluginTypeId, entry.RequestedFallback, logger, builtOn, ct).ConfigureAwait(false);
        try { return Activate(entry, facade); }
        catch
        {
            await DisposeHostServicesAsync(facade).ConfigureAwait(false);
            throw;
        }
    }

    private Task RetireAllAsync(IReadOnlyList<(SubscriberSlot Slot, BuiltSubscriber? Previous)> retiring) =>
        Task.WhenAll(retiring.Select(retired => RetireAsync(retired.Slot, retired.Previous)));

    private async Task RetireAsync(SubscriberSlot slot, BuiltSubscriber? previous)
    {
        try
        {
            await slot.WaitForDeliveriesAsync().WaitAsync(DeliveryDrainBound, _timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "An alert delivery on the slot of plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}') is still running after {Bound}; the replaced facade is disposed anyway.",
                slot.Entry.Name, slot.Entry.OwnerPluginTypeId, DeliveryDrainBound);
        }

        await DisposePooledAsync(previous, slot.Entry).ConfigureAwait(false);
        try
        {
            await DisposeHostServicesAsync(previous?.HostServices).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Disposing the replaced facade of plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}') threw.",
                slot.Entry.Name, slot.Entry.OwnerPluginTypeId);
        }
    }

    private async Task DisposeAllAsync(
        IReadOnlyList<BuiltSubscriber> built, IReadOnlyList<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)> plan)
    {
        for (var index = 0; index < built.Count; index++)
            await DisposeBuiltAsync(built[index], plan[index].Type).ConfigureAwait(false);
    }

    private async Task DisposeBuiltAsync(BuiltSubscriber? built, PluginAlertSubscriberType entry)
    {
        if (built is null)
            return;
        await DisposePooledAsync(built, entry).ConfigureAwait(false);
        await DisposeHostServicesAsync(built.HostServices).ConfigureAwait(false);
    }

    private async Task DisposePooledAsync(BuiltSubscriber? built, PluginAlertSubscriberType entry)
    {
        if (built?.Subscriber is not PooledAlertSubscriber pooled)
            return;
        try
        {
            await pooled.DisposeAsync().AsTask().WaitAsync(DeliveryDrainBound, _timeProvider).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "Closing the scope of the pooled alert subscriber '{Type}' (owner '{Owner}') is still running after {Bound}; the facade is disposed anyway.",
                entry.Name, entry.OwnerPluginTypeId, DeliveryDrainBound);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Disposing the pooled alert subscriber '{Type}' (owner '{Owner}') threw.", entry.Name, entry.OwnerPluginTypeId);
        }
    }

    private static string ShortNameOf(string name) => name[(name.LastIndexOfAny(['.', '+']) + 1)..];

    private static bool IsOwnedBy(PluginAlertSubscriberType entry, string pluginTypeId) =>
        string.Equals(entry.OwnerPluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase);

    private static string ReasonOf(Exception ex) => ex.Message;
}
