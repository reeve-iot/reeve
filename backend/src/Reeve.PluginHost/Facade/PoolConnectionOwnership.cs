using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Facade;

internal sealed partial class PoolConnectionOwnership(Guid instanceId, HostCalls calls, TimeProvider timeProvider, ILogger logger, bool ready = true)
    : IPluginConnectionOwnership, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<string, PoolLease> leases = [];
    private readonly HashSet<string> lostBeforeKnown = [];
    private readonly CancellationTokenSource stop = new();
    private IInputPlugin? attached;
    private int acquiring;
    private bool checking;
    private bool disposed;
    private bool lostForGood;
    private bool isReady = ready;

    public bool IsMultiReplica => true;

    public async Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        RequireReady();
        BeginAcquire();
        try
        {
            var sentAt = timeProvider.GetTimestamp();
            var response = await calls.CallAsync(
                LeaseTargets.Acquire,
                new LeaseAcquireRequest(instanceId, resourceId),
                PoolLeaseJson.Default.LeaseAcquireRequest,
                PoolLeaseJson.Default.LeaseAcquireResponse,
                cancellationToken,
                owner: CallOwner.Lease).ConfigureAwait(false);
            return Take(response, resourceId, sentAt);
        }
        finally
        {
            EndAcquire();
        }
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(command);
        return HolderCallAsync(
            resourceId,
            input => input.SendDeviceCommandAsync(deviceSourceId, command, cancellationToken),
            () => calls.CallAsync(
                LeaseTargets.HolderCommand,
                new HolderTypedCommandRequest(instanceId, resourceId, deviceSourceId, command),
                PoolLeaseJson.Default.HolderTypedCommandRequest,
                PoolProtocolJson.Default.PoolEmpty,
                cancellationToken,
                PoolLeaseLimits.HolderCallDeadline,
                CallOwner.Holder));
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(commandName);
        ArgumentNullException.ThrowIfNull(payloadJson);
        return HolderCallAsync(
            resourceId,
            input => input.SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken),
            () => calls.CallAsync(
                LeaseTargets.HolderRawCommand,
                new HolderRawCommandRequest(instanceId, resourceId, deviceSourceId, commandName, payloadJson),
                PoolLeaseJson.Default.HolderRawCommandRequest,
                PoolProtocolJson.Default.PoolEmpty,
                cancellationToken,
                PoolLeaseLimits.HolderCallDeadline,
                CallOwner.Holder));
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        return HolderCallAsync(
            resourceId,
            input => input.TriggerResyncAsync(cancellationToken),
            () => calls.CallAsync(
                LeaseTargets.HolderResync,
                new HolderResyncRequest(instanceId, resourceId),
                PoolLeaseJson.Default.HolderResyncRequest,
                PoolProtocolJson.Default.PoolEmpty,
                cancellationToken,
                PoolLeaseLimits.HolderCallDeadline,
                CallOwner.Holder));
    }

    internal int LeaseCount
    {
        get
        {
            lock (gate)
            {
                return leases.Count;
            }
        }
    }

    internal void MarkReady()
    {
        lock (gate)
        {
            isReady = true;
        }
    }

    internal void Attach(IReevePlugin plugin)
    {
        lock (gate)
        {
            if (!disposed)
            {
                Volatile.Write(ref attached, plugin as IInputPlugin);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        PoolLease[] held;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            Volatile.Write(ref attached, null);
            held = leases.Values.ToArray();
        }

        await stop.CancelAsync().ConfigureAwait(false);
        foreach (var lease in held)
        {
            lease.Lose();
        }
    }

    internal bool Owns(string resourceId)
    {
        PoolLease[] candidates;
        lock (gate)
        {
            candidates = leases.Values.Where(lease => lease.ResourceId == resourceId).ToArray();
        }

        return candidates.Any(lease => lease.IsOwned());
    }

    internal void Lose(IReadOnlyList<string> leaseIds)
    {
        var known = new List<PoolLease>();
        lock (gate)
        {
            foreach (var id in leaseIds)
            {
                if (leases.TryGetValue(id, out var lease))
                {
                    known.Add(lease);
                }
                else if (acquiring > 0)
                {
                    lostBeforeKnown.Add(id);
                }
            }
        }

        foreach (var lease in known)
        {
            lease.Lose();
        }
    }

    internal void LoseAll()
    {
        PoolLease[] held;
        lock (gate)
        {
            lostForGood = true;
            held = leases.Values.ToArray();
        }

        foreach (var lease in held)
        {
            lease.Lose();
        }
    }

    internal void Forget(PoolLease lease)
    {
        lock (gate)
        {
            if (leases.TryGetValue(lease.Id, out var held) && ReferenceEquals(held, lease))
            {
                leases.Remove(lease.Id);
            }
        }
    }

    internal async Task ReleaseAsync(PoolLease lease)
    {
        lock (gate)
        {
            if (leases.TryGetValue(lease.Id, out var held) && ReferenceEquals(held, lease))
            {
                leases.Remove(lease.Id);
            }

            if (disposed)
            {
                return;
            }
        }

        await SendReleaseAsync(lease.Id).ConfigureAwait(false);
    }

    private async Task HolderCallAsync(string resourceId, Func<IInputPlugin, Task> runHere, Func<Task<PoolEmpty>> send)
    {
        if (PoolForwardedCall.IsRunning)
        {
            throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.AlreadyForwarded);
        }

        if (Volatile.Read(ref attached) is { } input && Owns(resourceId))
        {
            await PoolForwardedCall.RunAsync(() => runHere(input)).ConfigureAwait(false);
            return;
        }

        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw PoolHolderFaults.ToPluginException(exception, resourceId);
        }
    }

    private IPluginConnectionLease? Take(LeaseAcquireResponse response, string resourceId, long sentAt)
    {
        if (response.LeaseId is not { } leaseId)
        {
            return null;
        }

        if (response.ValidForMs <= 0 || timeProvider.GetTimestamp() >= PoolLease.DeadlineOf(timeProvider, sentAt, response.ValidForMs))
        {
            _ = SendReleaseAsync(leaseId);
            return null;
        }

        PoolLease? lease = new PoolLease(this, timeProvider, logger, leaseId, resourceId, sentAt, response.ValidForMs);
        var startChecks = false;
        var release = false;
        lock (gate)
        {
            if (disposed || lostForGood)
            {
                lease = null;
            }
            else if (lostBeforeKnown.Contains(leaseId))
            {
                lease = null;
                release = true;
            }
            else
            {
                leases[leaseId] = lease;
                startChecks = !checking;
                checking = true;
            }
        }

        if (lease is null)
        {
            if (release)
            {
                _ = SendReleaseAsync(leaseId);
            }

            return null;
        }

        lease.Start();
        if (startChecks)
        {
            _ = PoolLease.Unflowed(() => CheckLoopAsync());
        }

        return lease;
    }

    private void RequireReady()
    {
        lock (gate)
        {
            if (!isReady)
            {
                throw new InvalidOperationException("A connection lease can be acquired once the plugin instance has been created: from StartAsync on, not from its factory or constructor.");
            }
        }
    }

    private void BeginAcquire()
    {
        lock (gate)
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(PoolConnectionOwnership));
            }

            acquiring++;
        }
    }

    private void EndAcquire()
    {
        lock (gate)
        {
            if (--acquiring == 0)
            {
                lostBeforeKnown.Clear();
            }
        }
    }

    private async Task SendReleaseAsync(string leaseId)
    {
        try
        {
            await calls.CallAsync(
                LeaseTargets.Release,
                new LeaseReleaseRequest(instanceId, leaseId),
                PoolLeaseJson.Default.LeaseReleaseRequest,
                PoolProtocolJson.Default.PoolEmpty,
                CancellationToken.None,
                owner: CallOwner.Lease).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogReleaseFailed(logger, exception, instanceId);
        }
    }

    private async Task CheckLoopAsync()
    {
        using var ticker = new PeriodicTimer(PoolLeaseLimits.CheckInterval, timeProvider);
        try
        {
            while (await ticker.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                if (!await CheckOnceAsync().ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            lock (gate)
            {
                checking = false;
            }

            LogCheckLoopFailed(logger, exception, instanceId);
        }
    }

    private async Task<bool> CheckOnceAsync()
    {
        PoolLease[] listed;
        lock (gate)
        {
            listed = leases.Values.Where(lease => !lease.IsLost).ToArray();
            if (listed.Length == 0)
            {
                checking = false;
                return false;
            }
        }

        var sentAt = timeProvider.GetTimestamp();
        LeaseCheckResponse response;
        try
        {
            response = await calls.CallAsync(
                LeaseTargets.Check,
                new LeaseCheckRequest(instanceId, listed.Select(lease => lease.Id).ToArray()),
                PoolLeaseJson.Default.LeaseCheckRequest,
                PoolLeaseJson.Default.LeaseCheckResponse,
                stop.Token,
                PoolLeaseLimits.CheckDeadline,
                CallOwner.Lease).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            throw;
        }
        catch (HostCallFailedException exception) when (exception.Code == PluginCallCodes.InstanceUnknown)
        {
            LoseAll();
            return true;
        }
        catch (Exception exception)
        {
            LogCheckFailed(logger, exception, instanceId);
            return true;
        }

        var held = new Dictionary<string, int>();
        foreach (var validity in response.Held)
        {
            held.TryAdd(validity.LeaseId, validity.ValidForMs);
        }

        foreach (var lease in listed)
        {
            if (held.TryGetValue(lease.Id, out var validForMs) && validForMs > 0)
            {
                lease.Extend(sentAt, validForMs);
            }
            else
            {
                lease.Lose();
            }
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Releasing a connection lease of the instance {InstanceId} failed; the backend releases a lease no check lists.")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A connection lease check of the instance {InstanceId} failed; the leases keep their deadlines.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception, Guid instanceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "The connection lease check loop of the instance {InstanceId} ended unexpectedly.")]
    private static partial void LogCheckLoopFailed(ILogger logger, Exception exception, Guid instanceId);
}
