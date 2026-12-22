using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Reeve.Application.Abstractions;

public static class ClusterChannels
{
    public const string PluginInstall = "plugin_install_events";
    public const string SecretRefreshRequested = "secret_refresh_requested";
    public const string SecretRefreshCandidates = "secret_refresh_candidates";
    public const string UserLocationUpdates = "user_location_updates";
    public const string WorkflowRestartCancel = "workflow_restart_cancel";
    public const string WorkflowDebugCommands = "workflow_debug_commands";
    public const string WorkflowDebugBreakpoints = "workflow_debug_breakpoints";

    public const string WorkflowDebugCommandAcks = "workflow_debug_command_acks";
    public const string WorkflowWatchersChanged = "workflow_watchers_changed";

    public const string ObjectStorageMigrationTriggered = "object_storage_migration_triggered";

    public const string MatterBridgeInboundFrame = "matter_bridge_inbound_frame";

    public const string MatterBridgeLiveState = "matter_bridge_live_state";

    public const string GatewayPresenceEvents = "workload_presence_events";

    public const string GatewayCommandNudge = "workload_command_nudge";

    public const string GatewayCommandCompleted = "workload_command_completed";

    public const string GatewaySessionTerminate = "workload_session_terminate";

    public const string GatewayFrameNudge = "workload_frame_nudge";

    public const string WorkloadReconcileRequest = "workload_reconcile_request";

    public const string ModuleSwapAck = "workload_module_swap_ack";

    public const string ObservationAppended = "observation_appended";

    public const string HubCredentialRevoked = "hub_credential_revoked";

    public const string DeviceIngestViewChanged = "device_ingest_view_changed";

    public const string DeviceHistorySweepRequested = "device_history_sweep_requested";

    public const string MatterBridgeButtonPress = "matter_bridge_button_press";

    public const string TrustedKeysRevalidationRequested = "trusted_keys_revalidation_requested";

    public const string ConfigurationChanged = "configuration_changed";

    public static readonly IReadOnlyList<string> All = new[]
    {
        PluginInstall,
        SecretRefreshRequested,
        SecretRefreshCandidates,
        UserLocationUpdates,
        WorkflowRestartCancel,
        WorkflowDebugCommands,
        WorkflowDebugBreakpoints,
        WorkflowDebugCommandAcks,
        WorkflowWatchersChanged,
        ObjectStorageMigrationTriggered,
        MatterBridgeInboundFrame,
        MatterBridgeLiveState,
        GatewayPresenceEvents,
        GatewayCommandNudge,
        GatewayCommandCompleted,
        GatewaySessionTerminate,
        GatewayFrameNudge,
        WorkloadReconcileRequest,
        ModuleSwapAck,
        ObservationAppended,
        HubCredentialRevoked,
        DeviceIngestViewChanged,
        DeviceHistorySweepRequested,
        MatterBridgeButtonPress,
        TrustedKeysRevalidationRequested,
        ConfigurationChanged,
    };
}

public sealed record ClusterEnvelope<T>(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("originReplicaId")] string OriginReplicaId,
    [property: JsonPropertyName("payload")] T Payload);

public sealed record ClusterSignal;
public sealed record SecretRefreshCandidateMessage(IReadOnlyList<string> References, string OriginReplicaId);

public interface IClusterBus
{
    Task PublishAsync<T>(string channel, T payload, CancellationToken cancellationToken = default);

    Task<long> PublishCountedAsync<T>(string channel, T payload, CancellationToken cancellationToken = default);

    IDisposable Subscribe<T>(
        string channel,
        Func<T, CancellationToken, Task> handler,
        Func<CancellationToken, Task>? onReconcile = null);
}
