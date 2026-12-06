using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Infrastructure.Plugins.Cluster;

internal sealed class PluginConnectionOwnership : IPluginConnectionOwnership
{
    private readonly IClusterMutexProvider _mutexes;
    private readonly PluginHolderCalls _holderCalls;
    private readonly string _pluginTypeId;
    private readonly Guid _instanceId;

    public PluginConnectionOwnership(IClusterMutexProvider mutexes, PluginHolderCalls holderCalls, string pluginTypeId, Guid instanceId)
    {
        _mutexes = mutexes ?? throw new ArgumentNullException(nameof(mutexes));
        _holderCalls = holderCalls ?? throw new ArgumentNullException(nameof(holderCalls));
        _pluginTypeId = pluginTypeId ?? throw new ArgumentNullException(nameof(pluginTypeId));
        _instanceId = instanceId;
    }

    public bool IsMultiReplica => true;

    public async Task<IPluginConnectionLease?> TryAcquireAsync(string resourceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);

        var key = LockKey(resourceId);
        var mutex = await _mutexes.TryAcquireAsync(key, cancellationToken).ConfigureAwait(false);
        if (mutex is null) return null;

        _holderCalls.Leases.Track(key, mutex);
        return new MutexLease(resourceId, key, mutex, _holderCalls.Leases);
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(command);
        return ForwardAsync(resourceId, PluginHolderCall.Typed(deviceSourceId, command), cancellationToken);
    }

    public Task SendDeviceCommandToHolderAsync(string resourceId, string deviceSourceId, string commandName, string payloadJson,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        ArgumentException.ThrowIfNullOrEmpty(deviceSourceId);
        ArgumentNullException.ThrowIfNull(commandName);
        ArgumentNullException.ThrowIfNull(payloadJson);
        return ForwardAsync(resourceId, PluginHolderCall.Raw(deviceSourceId, commandName, payloadJson), cancellationToken);
    }

    public Task TriggerResyncOnHolderAsync(string resourceId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(resourceId);
        return ForwardAsync(resourceId, PluginHolderCall.Resync(), cancellationToken);
    }

    internal string LockKey(string resourceId) => PluginHolderCalls.LeaseKey(_pluginTypeId, _instanceId, resourceId);

    private Task ForwardAsync(string resourceId, PluginHolderCall call, CancellationToken cancellationToken) =>
        _holderCalls.ForwardAsync(_pluginTypeId, _instanceId, resourceId, call, cancellationToken);

    private sealed class MutexLease(string resourceId, string key, IClusterMutex mutex, PluginConnectionLeases leases) : ITimedConnectionLease
    {
        public string ResourceId { get; } = resourceId;
        public CancellationToken Lost => mutex.Lost;
        public TimeSpan RemainingValidity => mutex.RemainingValidity;
        public Task<bool> IsStillOwnedAsync(CancellationToken cancellationToken = default) => mutex.IsValidAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            leases.Untrack(key, mutex);
            return mutex.DisposeAsync();
        }
    }
}
