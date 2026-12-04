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
    PluginLoadResult? pluginLoadResult = null,
    IServiceProvider? serviceProvider = null,
    TimeProvider? timeProvider = null,
    PooledAlertSubscribers? pooledSubscribers = null) : ISystemAlertBus, IAlertSubscriberGrants, IAlertSubscriberSlots, IDisposable, IAsyncDisposable
{
    private const int InitialRetrySeconds = 5;
    private const int InitialArmAttempts = 3;
    private const int MaximumRetrySeconds = 300;
    internal static readonly TimeSpan DeliveryDrainBound = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly PooledAlertSubscribers? _pooledSubscribers = pooledSubscribers;
    private volatile SubscriberSlot[]? _slots;
    private readonly SemaphoreSlim _buildGate = new(1, 1);
    private IReadOnlyList<PluginAlertSubscriberType> _pendingEntries = pluginLoadResult?.SystemAlertSubscriberTypes ?? [];

    private sealed class SubscriberSlot(PluginAlertSubscriberType entry)
    {
        private readonly object deliveryLock = new();
        private int deliveries;
        private TaskCompletionSource? drained;
        private volatile PluginAlertSubscriberType _entry = entry;
        public PluginAlertSubscriberType Entry => _entry;

        public volatile BuiltSubscriber? Current;

        public volatile bool RetryFacadeBuild = true;

        public long RetryAfterUtcTicks;

        public int FacadeBuildFailures;

        public BuiltSubscriber? BeginDelivery()
        {
            lock (deliveryLock) { var current = Current; if (current?.Subscriber is null) return null; if (deliveries++ == 0) drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); return current; }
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
                RetryFacadeBuild = false;
                FacadeBuildFailures = 0;
                Volatile.Write(ref RetryAfterUtcTicks, 0);
                return previous;
            }
        }
        public BuiltSubscriber? Withdraw()
        {
            lock (deliveryLock) { var previous = Current; Current = null; RetryFacadeBuild = false; return previous; }
        }
    }

    private sealed record BuiltSubscriber(ISystemAlertSubscriber? Subscriber, PluginGrantSnapshot? Grant, bool Withdrawn, IPluginHostServices? HostServices = null);

    private async Task<SubscriberSlot[]?> GetSlotsAsync(CancellationToken ct)
    {
        if (_slots is null)
        {
            await _buildGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                _slots ??= (pluginLoadResult is null || serviceProvider is null)
                    ? []
                    : await BuildSlotsAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _buildGate.Release();
            }
        }

        return _slots;
    }

    private async Task<SubscriberSlot[]> BuildSlotsAsync(CancellationToken ct)
    {
        var entries = _pendingEntries;
        var slots = new SubscriberSlot[entries.Count];
        using var scope = serviceProvider!.CreateScope();
        var scoped = scope.ServiceProvider;
        for (var index = 0; index < entries.Count; index++)
        {
            var slot = new SubscriberSlot(entries[index]);
            await TryBuildInitialAsync(slot, scoped, ct).ConfigureAwait(false);
            slots[index] = slot;
        }

        return slots;
    }

    private async Task TryBuildInitialAsync(SubscriberSlot slot, IServiceProvider scoped, CancellationToken ct)
    {
        for (var attempt = 0; attempt < InitialArmAttempts; attempt++)
        {
            if (!await BuildInitialOnceAsync(slot, scoped, ct).ConfigureAwait(false))
                return;
        }
    }

    private async Task<bool> BuildInitialOnceAsync(SubscriberSlot slot, IServiceProvider scoped, CancellationToken ct)
    {
        var guard = scoped.GetService<IPluginGenerationGuard>();
        var builtOn = guard?.BeginBuild();
        IPluginHostServices facade;
        try
        {
            facade = await PluginExtensionGrantScope
                .BuildAsync(scoped, slot.Entry.OwnerPluginTypeId, slot.Entry.RequestedFallback, logger, builtOn, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            slot.FacadeBuildFailures++;
            var seconds = Math.Min(InitialRetrySeconds * Math.Pow(2, slot.FacadeBuildFailures - 1), MaximumRetrySeconds);
            Volatile.Write(ref slot.RetryAfterUtcTicks, _timeProvider.GetUtcNow().AddSeconds(seconds).UtcTicks);
            if (slot.FacadeBuildFailures == 1)
            {
                logger.LogWarning(ex,
                    "Failed to build grant-scoped facade for plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}'); it will be retried after backoff.",
                    slot.Entry.Name, slot.Entry.OwnerPluginTypeId);
            }
            else
            {
                logger.LogDebug(ex,
                    "Retry {Attempt} failed to build grant-scoped facade for plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}'); another retry is scheduled after backoff.",
                    slot.FacadeBuildFailures, slot.Entry.Name, slot.Entry.OwnerPluginTypeId);
            }
            return false;
        }

        try
        {
            var built = Activate(slot.Entry, facade, scoped);
            bool Install() { slot.Current = built; return true; }
            if (!(guard is null ? Install() : guard.TryArm(slot.Entry.OwnerPluginTypeId, builtOn, Install)))
            {
                await DisposeBuiltAsync(built, slot.Entry).ConfigureAwait(false);
                slot.RetryFacadeBuild = true;
                Volatile.Write(ref slot.RetryAfterUtcTicks, 0);
                logger.LogInformation(
                    "Plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}') was built on a permission grant that changed while it was built; building it again.",
                    slot.Entry.Name, slot.Entry.OwnerPluginTypeId);
                return true;
            }

            slot.RetryFacadeBuild = false;
            slot.FacadeBuildFailures = 0;
            Volatile.Write(ref slot.RetryAfterUtcTicks, 0);
            return false;
        }
        catch (Exception ex)
        {
            slot.RetryFacadeBuild = false;
            slot.FacadeBuildFailures = 0;
            Volatile.Write(ref slot.RetryAfterUtcTicks, 0);
            await DisposeHostServicesAsync(facade).ConfigureAwait(false);
            slot.Current = new BuiltSubscriber(null, null, Withdrawn: false);
            logger.LogWarning(ex,
                "Failed to activate plugin ISystemAlertSubscriber '{Type}' (owner '{Owner}') under the grant-scoped provider; skipping. A plugin alert subscriber may inject only IPluginHostServices (+ a logger).",
                slot.Entry.Name, slot.Entry.OwnerPluginTypeId);
            return false;
        }
    }

    private async Task<BuiltSubscriber> BuildOneAsync(
        IServiceProvider scoped, PluginAlertSubscriberType entry, PluginGrantSnapshot identity,
        Reeve.Cluster.IGeneration? builtOn, CancellationToken ct)
    {
        var facade = await PluginExtensionGrantScope
            .BuildForIdentityAsync(scoped, entry.OwnerPluginTypeId, identity.RepositoryId, identity.Requested,
                logger, builtOn, ct).ConfigureAwait(false);
        try { return Activate(entry, facade, scoped); }
        catch
        {
            await DisposeHostServicesAsync(facade).ConfigureAwait(false);
            throw;
        }
    }

    private BuiltSubscriber Activate(PluginAlertSubscriberType entry, IPluginHostServices facade, IServiceProvider scoped)
    {
        if (entry.Pooled is not null)
        {
            var pooled = (_pooledSubscribers ?? throw new InvalidOperationException("The pooled alert subscribers are not available."))
                .Create(entry, facade);
            return new BuiltSubscriber(pooled, PluginGrantSnapshot.Of(facade), Withdrawn: false, facade);
        }

        var scopedProvider = new PluginScopedActivationProvider(facade, scoped);
        var subscriber = (ISystemAlertSubscriber)ActivatorUtilities.CreateInstance(scopedProvider, entry.Type);
        return new BuiltSubscriber(subscriber, PluginGrantSnapshot.Of(facade), Withdrawn: false, facade);
    }

    private static async ValueTask DisposeHostServicesAsync(IPluginHostServices? host)
    {
        if (host is IAsyncDisposable disposable) await disposable.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        foreach (var slot in _slots ?? [])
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

        var slotsWereCached = _slots is not null;
        var slots = await GetSlotsAsync(ct).ConfigureAwait(false);
        if (slots is null)
        {
            return;
        }

        foreach (var slot in slots)
        {
            if (slot.BeginDelivery() is { Subscriber: { } pluginSubscriber })
            {
                try { await DeliverAsync(pluginSubscriber, alert, ct).ConfigureAwait(false); }
                finally { slot.EndDelivery(); }
            }
        }

        if (slotsWereCached)
        {
            _ = RetryFailedFacadeBuildsAsync(slots);
        }
    }

    private async Task RetryFailedFacadeBuildsAsync(SubscriberSlot[] slots)
    {
        await Task.Yield();
        if (!slots.Any(slot => IsRetryDue(slot)))
        {
            return;
        }

        if (!await _buildGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            foreach (var slot in slots)
            {
                if (!IsRetryDue(slot))
                {
                    continue;
                }

                using var scope = serviceProvider!.CreateScope();
                await TryBuildInitialAsync(slot, scope.ServiceProvider, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "An alert subscriber facade retry could not complete; another publish will retry it after backoff.");
        }
        finally
        {
            _buildGate.Release();
        }
    }

    private bool IsRetryDue(SubscriberSlot slot) => slot.RetryFacadeBuild
        && _timeProvider.GetUtcNow().UtcTicks >= Volatile.Read(ref slot.RetryAfterUtcTicks);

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
        if (slots is null)
        {
            return [];
        }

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
            if (_slots?.FirstOrDefault(candidate => ReferenceEquals(candidate.Current?.Grant, seen.Grant)) is not { } slot)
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

    public bool HoldsSlotsOf(string pluginTypeId) =>
        (_slots?.Select(slot => slot.Entry) ?? _pendingEntries).Any(entry => IsOwnedBy(entry, pluginTypeId));

    public async Task<AlertSubscriberReplacement> ReplaceOwnedAsync(
        string pluginTypeId, IReadOnlyList<PluginAlertSubscriberType> types, RegistryCommit commit,
        CancellationToken cancellationToken)
    {
        await _buildGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var slots = _slots ??= await BuildSlotsAsync(cancellationToken).ConfigureAwait(false);
            var withdrawn = slots.Where(slot => IsOwnedBy(slot.Entry, pluginTypeId)).ToList();
            var plan = new List<(SubscriberSlot? Slot, PluginAlertSubscriberType Type)>(types.Count);
            foreach (var type in types)
            {
                var match = withdrawn.FirstOrDefault(slot =>
                    string.Equals(slot.Entry.Name, type.Name, StringComparison.Ordinal));
                if (match is not null)
                    withdrawn.Remove(match);
                plan.Add((match, type));
            }

            for (var attempt = 0; attempt < InitialArmAttempts; attempt++)
            {
                using var scope = serviceProvider!.CreateScope();
                var scoped = scope.ServiceProvider;
                var guard = scoped.GetService<IPluginGenerationGuard>();
                var builtOn = guard?.BeginBuild();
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
                        return new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Failed,
                            $"`{type.Name}` could not be built: {ReasonOf(ex)}");
                    }
                }

                if (!commit(static () => { }))
                {
                    await DisposeAllAsync(built, plan).ConfigureAwait(false);
                    return new AlertSubscriberReplacement(AlertSubscriberReplacementResult.Superseded);
                }

                var retiring = new List<(SubscriberSlot Slot, BuiltSubscriber? Previous)>();
                bool Apply()
                {
                    var added = new List<SubscriberSlot>();
                    for (var index = 0; index < plan.Count; index++)
                    {
                        if (plan[index].Slot is { } slot)
                            retiring.Add((slot, slot.ReplaceWith(plan[index].Type, built[index])));
                        else
                            added.Add(new SubscriberSlot(plan[index].Type) { Current = built[index], RetryFacadeBuild = false });
                    }

                    foreach (var slot in withdrawn)
                        retiring.Add((slot, slot.Withdraw()));
                    _slots = [.. slots.Except(withdrawn), .. added];
                    return true;
                }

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

    public async Task<AlertSubscriberWithdrawal> WithdrawOwnedAsync(string pluginTypeId)
    {
        await _buildGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_slots is not { } slots)
            {
                _pendingEntries = [.. _pendingEntries.Where(entry => !IsOwnedBy(entry, pluginTypeId))];
                return new AlertSubscriberWithdrawal(0, Task.CompletedTask);
            }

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
        try { return Activate(entry, facade, scoped); }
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

    private static string ReasonOf(Exception ex) =>
        (ex as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? ex.Message;
}
