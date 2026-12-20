using Microsoft.Extensions.Logging;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.PluginHost.Facade;

internal sealed class PoolConnectionOwnership(ILogger logger) : IPluginConnectionOwnership, IAsyncDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, ActivationLease> leases = [];
    private IInputPlugin? attached;
    private bool disposed;

    public bool IsMultiReplica => true;

    public Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (leases.ContainsKey(resourceId))
            {
                return Task.FromResult<IPluginConnectionLease?>(null);
            }

            var lease = new ActivationLease(this, resourceId, logger);
            leases.Add(resourceId, lease);
            return Task.FromResult<IPluginConnectionLease?>(lease);
        }
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(command);
        return HolderCallAsync(resourceId, input => input.SendDeviceCommandAsync(deviceSourceId, command, cancellationToken));
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(commandName);
        ArgumentNullException.ThrowIfNull(payloadJson);
        return HolderCallAsync(resourceId, input => input.SendDeviceCommandAsync(deviceSourceId, commandName, payloadJson, cancellationToken));
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        return HolderCallAsync(resourceId, input => input.TriggerResyncAsync(cancellationToken));
    }

    internal void Attach(IReevePlugin plugin)
    {
        lock (gate)
        {
            if (!disposed)
            {
                attached = plugin as IInputPlugin;
            }
        }
    }

    internal bool Owns(string resourceId)
    {
        lock (gate)
        {
            return leases.ContainsKey(resourceId);
        }
    }

    internal void Forget(ActivationLease lease)
    {
        lock (gate)
        {
            if (leases.TryGetValue(lease.ResourceId, out var held) && ReferenceEquals(held, lease))
            {
                leases.Remove(lease.ResourceId);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        ActivationLease[] held;
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            attached = null;
            held = [.. leases.Values];
        }

        foreach (var lease in held)
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }

    private Task HolderCallAsync(string resourceId, Func<IInputPlugin, Task> runHere)
    {
        if (PoolForwardedCall.IsRunning)
        {
            throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.AlreadyForwarded);
        }

        IInputPlugin? input;
        lock (gate)
        {
            input = leases.ContainsKey(resourceId) ? attached : null;
        }

        return input is null
            ? throw new PluginHolderUnavailableException(resourceId, PluginHolderUnavailableReason.NoHolder)
            : PoolForwardedCall.RunAsync(() => runHere(input));
    }
}
