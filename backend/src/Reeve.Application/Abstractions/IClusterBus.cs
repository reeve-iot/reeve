using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Application.Abstractions;

public static class ClusterChannels
{
    public const string ObjectStorageStateChanged = "object_storage_state_changed";

    public const string MatterBridgeLiveState = "matter_bridge_live_state";

    public const string WorkloadReconcileRequest = "workload_reconcile_request";


    public const string HubCredentialRevoked = "hub_credential_revoked";

    public const string HubRelay = "hub_relay";

    public const string DeviceIngestViewChanged = "device_ingest_view_changed";

    public const string PoolMembershipChanged = "pool_membership_changed";

    public const string MatterBridgeButtonPress = "matter_bridge_button_press";

    public const string ConfigurationChanged = "configuration_changed";

    public const string MessagesMissed = "messages_missed";

    public static readonly IReadOnlyList<string> All = new[]
    {
        ObjectStorageStateChanged,
        MatterBridgeLiveState,
        WorkloadReconcileRequest,
        HubCredentialRevoked,
        HubRelay,
        DeviceIngestViewChanged,
        PoolMembershipChanged,
        MatterBridgeButtonPress,
        ConfigurationChanged,
        MessagesMissed,
    };
}

public sealed record ClusterSignal;

public interface IClusterBus
{
    Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default);

    Task PublishToAsync<T>(
        IReadOnlyCollection<string> replicaIds, string channel, T payload, CancellationToken cancellationToken = default);

    IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null);
}
