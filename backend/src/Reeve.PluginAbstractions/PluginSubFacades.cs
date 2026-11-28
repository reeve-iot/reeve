using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions.Automations;
using Reeve.PluginAbstractions.Mqtt;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.PluginAbstractions;

/// <summary>devices.read — read OTHER plugins' devices, filtered by granted device-type scope.
/// Own devices are always fully accessible regardless of grant.</summary>
public interface IDeviceReadAccess
{
    /// <summary>Filtered list: own ∪ (devices.read ∧ type ∈ granted). Never the raw IDeviceService.</summary>
    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesAsync(CancellationToken ct);

    /// <summary>Single-op by id, RE-CHECKED (not just list-filtered): null when not visible to this plugin.</summary>
    Task<TypedDeviceDetailResponse?> GetDeviceAsync(Guid deviceId, CancellationToken ct);

    /// <summary>Runs the read AS the supplied LOCAL <paramref name="userId"/> (RBAC) while STILL
    /// post-filtering by this plugin's ownership + granted type scope (permission) — same gate as <see cref="GetVisibleDevicesAsync"/>.</summary>
    Task<IReadOnlyCollection<TypedDeviceSummaryResponse>> GetVisibleDevicesForUserAsync(Guid userId, CancellationToken ct);

    /// <summary>Runs as <paramref name="userId"/>, returning only devices visible to this plugin. An
    /// id the plugin may not see is silently dropped — never an out-of-scope leak.</summary>
    Task<IReadOnlyCollection<TypedDeviceDetailResponse>> GetVisibleDevicesForUserAsync(Guid userId, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct);

    /// <summary>The device-state snapshots of the devices this plugin may see, filtered for it: never the shared
    /// feed. Each subscribed handler has its own queue of 256 snapshots and runs off the host's ingest path, one
    /// snapshot at a time. One device source's snapshots arrive in publish order; snapshots of different sources may
    /// not. When the handler falls behind and the queue is full, a newer snapshot of the same device source replaces
    /// the queued one, so only intermediate states are lost, never a source's latest.
    /// The token a handler receives is cancelled when its subscription is released. Delivery is not ordered relative
    /// to <see cref="TypedStateFeed"/>.</summary>
    IDeviceStateFeed StateFeed { get; }

    /// <summary>The typed state snapshots of the devices this plugin may see, delivered with the same per-handler
    /// queue, replacement and cancellation as <see cref="StateFeed"/>, and not ordered relative to it.</summary>
    ITypedDeviceStateFeed TypedStateFeed { get; }
    IPluginDeviceMetadata DeviceMetadata { get; }
}

/// <summary>devices.events.write — report an event onto a device this plugin does NOT own. A detector that
/// watches somebody else's camera needs no cooperation from that camera's plugin, which never learns of it.</summary>
public interface IDeviceEventContribution
{
    /// <summary>False when the device is not visible to this plugin (own ∪ type ∈ granted) — the same gate as
    /// <see cref="IDeviceReadAccess.GetDeviceAsync"/>. Nothing is optional: an omitted default is baked in.</summary>
    Task<bool> ContributeEventAsync(
        Guid deviceId, DeviceEventOccurredEvent @event, DateTimeOffset? observedAtUtc, CancellationToken ct);
}

/// <summary>devices.control — actuate OTHER plugins' devices (own always controllable).</summary>
public interface IDeviceControlAccess
{
    /// <summary>Denied (PluginPermissionDeniedException) if device not visible/controllable to this plugin.</summary>
    Task<DeviceCommandResponse> SendCanonicalCommandAsync(Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct);
    Task<DeviceCommandResponse> SetRawPropertiesAsync(Guid deviceId, IReadOnlyDictionary<string, JsonElement> properties, CancellationToken ct);

    /// <summary>Dispatches AS the supplied LOCAL <paramref name="userId"/> (RBAC) while STILL enforcing
    /// this plugin's ownership + type gate (permission) — an out-of-scope device throws and the underlying service is NEVER invoked.</summary>
    Task<DeviceCommandResponse> SendCanonicalCommandForUserAsync(Guid userId, Guid deviceId, CanonicalDeviceCommandRequest request, CancellationToken ct);
}

/// <summary>scenes.control — wraps the scene service.</summary>
public interface ISceneControlAccess
{
    Task WithSceneServiceAsync(Func<ISceneService, CancellationToken, Task> action, CancellationToken ct);
    Task<T> WithSceneServiceAsync<T>(Func<ISceneService, CancellationToken, Task<T>> action, CancellationToken ct);
}

/// <summary>settings — wraps the integration-settings store (secrets); was WithSettingsStoreAsync.</summary>
public interface ISettingsStoreAccess
{
    Task WithSettingsStoreAsync(Func<IIntegrationSettingsStore, CancellationToken, Task> action, CancellationToken ct);
    Task<T> WithSettingsStoreAsync<T>(Func<IIntegrationSettingsStore, CancellationToken, Task<T>> action, CancellationToken ct);
}

/// <summary>Read-only access to the CLIENT-side OAuth token store (tokens the backend obtained AS a
/// client from a third party), scoped to the OWNING plugin type — an id of a DIFFERENT plugin type returns null, so a plugin can never read another vendor's tokens.</summary>
public interface IOAuthClientTokenAccess
{
    /// <summary>The stored client token set for <paramref name="pluginInstanceId"/>, or null when the
    /// instance is unknown, belongs to a different plugin type, or has no stored tokens.</summary>
    Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken ct);
}

/// <summary>http.outbound — pooled egress. No raw IHttpClientFactory anywhere on the surface.</summary>
public interface IHttpEgress
{
    /// <summary>Framework-pooled client. Every request it sends runs through the host's egress pipeline (the SSRF address
    /// guard, the plugin's granted hosts and the operator's allowlist, and the plugin call log), every redirect hop is
    /// checked again, and of <paramref name="options"/> only the timeout and the certificate pins are read. By default
    /// the client caps how much of a response body it buffers. The cap covers only the client's own buffering
    /// (GetStringAsync, GetByteArrayAsync, GetAsync/SendAsync with ResponseContentRead): a read past it throws
    /// <see cref="HttpRequestException"/>. After ResponseHeadersRead or GetStreamAsync no content read is capped, so a
    /// plugin reading a body that way must bound how much it reads itself.</summary>
    HttpClient CreateHttpClient(PluginHttpClientOptions? options = null);
}

/// <summary>mqtt.outbound — a session to a broker the OPERATOR named, on the plugin's granted host allowlist. A broker
/// named here is checked against the plugin egress address rule at connect and receives only the credentials the plugin
/// supplied.</summary>
public interface IMqttEgress
{
    /// <exception cref="System.Exception">The broker was not named, or is not on the granted allowlist.</exception>
    IMqttConnection CreateMqttConnection(MqttConnectionOptions options);
}

/// <summary>storage — per-plugin object storage.</summary>
public interface IObjectStorageAccess
{
    IObjectStorage Storage { get; }
}

/// <summary>Opaque string RPC to a PEER plugin via the host — never a raw handle, never a shared CLR
/// type. The payload/reply contract is BETWEEN the two plugins; the host neither defines nor inspects it.</summary>
public interface IPeerPluginInvoke
{
    /// <summary>Own-exclusive roster of PEER-CALLABLE running instances (those exposing a handler).</summary>
    IReadOnlyCollection<PeerPluginRef> GetPeers();

    /// <summary>Invokes a peer plugin of type <paramref name="pluginTypeId"/>, optionally narrowed to
    /// one <paramref name="instanceId"/>. Throws NotAvailable/Ambiguous/PeerInvokeException per match count and call-depth/handler failure.</summary>
    Task<string> InvokeAsync(string pluginTypeId, string payload, Guid? instanceId = null, CancellationToken ct = default);
}

/// <summary>A peer plugin this plugin may invoke. Identity-only DTO; never an IOutputPlugin handle.</summary>
public sealed record PeerPluginRef(Guid InstanceId, string PluginTypeId);

/// <summary>Sends a command DOWN to this plugin's OWN managed workload instance(s) — resolution is
/// bound to the CALLING plugin's instance id, so a plugin can never command another plugin's workload (host-enforced). Fans out to EVERY online instance of the logical workloadId.</summary>
public interface IWorkloadCommandSender
{
    /// <summary>Dispatches to each ONLINE matching instance; never throws for a merely-offline or
    /// unknown workload. Reaches ONLY workloads owned by the calling plugin instance.</summary>
    ValueTask<WorkloadCommandDispatch> SendAdapterCommandAsync(string workloadId, AdapterCommand command, CancellationToken ct = default);

    /// <summary>Synchronous correlated request/response counterpart of <see cref="SendAdapterCommandAsync"/>.
    /// Security: awaits ONLY the calling plugin's own workload response, never another's (even by guessing CorrelationId). Non-positive <paramref name="timeout"/> throws <see cref="ArgumentOutOfRangeException"/>.</summary>
    Task<WorkloadCommandAwaitResult> SendAdapterCommandAndAwaitAsync(
        string workloadId, AdapterCommand command, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>Gate a PERIODIC, FLEET-WIDE sweep on <see cref="WorkloadSessionOwnership.Local"/> so
    /// only one replica runs it (else load multiplies on a serializing adapter). Default/Unknown is fail-OPEN — callers MUST treat it as permission to proceed.</summary>
    ValueTask<WorkloadSessionOwnership> GetSessionOwnershipAsync(string workloadId, CancellationToken ct = default)
        => ValueTask.FromResult(WorkloadSessionOwnership.Unknown);
}

/// <summary>Where the live session socket for a plugin's workload currently lives, relative to the
/// replica asking. See <see cref="IWorkloadCommandSender.GetSessionOwnershipAsync"/>.</summary>
public enum WorkloadSessionOwnership
{
    /// <summary>The host cannot answer (for example the presence store faulted). Treated
    /// exactly like <see cref="Local"/> — fail-OPEN — so an unanswerable host never stalls a fleet-wide sweep.</summary>
    Unknown = 0,

    /// <summary>The calling plugin owns no workload instance with this workloadId (nothing to locate).</summary>
    NoTarget,

    /// <summary>The workload is known but has no live session on ANY replica right now.</summary>
    NoSession,

    /// <summary>This replica holds the session socket — the owner. Fleet-wide sweeps belong here.</summary>
    Local,

    /// <summary>A PEER replica holds the session socket. Commands still route; sweeps should stand down.</summary>
    Remote,
}

/// <summary>The correlated adapter response plus an HONEST <see cref="WorkloadCommandAwaitOutcome"/>
/// to branch on. <see cref="Response"/> is non-null ONLY when Outcome is Completed.</summary>
public sealed record WorkloadCommandAwaitResult(
    WorkloadCommandAwaitOutcome Outcome,
    AdapterCommandResponse? Response)
{
    /// <summary>The caller owns no workload instance with this workloadId (nothing to command/await).</summary>
    public static readonly WorkloadCommandAwaitResult NoTarget = new(WorkloadCommandAwaitOutcome.NoTarget, null);

    /// <summary>The matched instance has no live session on the replica that could complete the await.</summary>
    public static readonly WorkloadCommandAwaitResult NoSession = new(WorkloadCommandAwaitOutcome.NoSession, null);

    /// <summary>A live session existed but the command send itself faulted (socket closing/faulted).</summary>
    public static readonly WorkloadCommandAwaitResult SendFailed = new(WorkloadCommandAwaitOutcome.SendFailed, null);

    /// <summary>The command was sent to a live session but no correlated response arrived before the timeout.</summary>
    public static readonly WorkloadCommandAwaitResult Timeout = new(WorkloadCommandAwaitOutcome.Timeout, null);

    /// <summary>The correlated <see cref="AdapterCommandResponse"/> arrived within the timeout.</summary>
    public static WorkloadCommandAwaitResult Completed(AdapterCommandResponse response) =>
        new(WorkloadCommandAwaitOutcome.Completed, response);
}

/// <summary>Honest outcome of a synchronous correlated command-await (<see cref="WorkloadCommandAwaitResult"/>).</summary>
public enum WorkloadCommandAwaitOutcome
{
    /// <summary>The correlated <see cref="AdapterCommandResponse"/> arrived within the timeout (<c>Response</c> is set).</summary>
    Completed = 0,

    /// <summary>The command was delivered to a live session but no correlated response arrived before the timeout.</summary>
    Timeout,

    /// <summary>The matched workload has no live session that could complete the await (offline, or owned by another replica).</summary>
    NoSession,

    /// <summary>The calling plugin owns no workload instance with this workloadId (nothing to command/await).</summary>
    NoTarget,

    /// <summary>A live session existed but the command send itself faulted (socket closing/faulted).</summary>
    SendFailed,
}

/// <summary>Aggregate outcome of a <see cref="IWorkloadCommandSender.SendAdapterCommandAsync"/> fan-out.
/// A single-instance owner collapses to that instance's own outcome; several instances summarise the whole fan-out.</summary>
public sealed record WorkloadCommandDispatch(
    WorkloadCommandDispatchOutcome Outcome,
    int Matched,
    int Delivered,
    int Failed)
{
    /// <summary>No workload instance of this workloadId is owned by the calling plugin (nothing to command).</summary>
    public static readonly WorkloadCommandDispatch NoTarget = new(WorkloadCommandDispatchOutcome.NoTarget, 0, 0, 0);
}

/// <summary>Summary status of a workload-command fan-out.</summary>
public enum WorkloadCommandDispatchOutcome
{
    /// <summary>The calling plugin owns no workload instance with this workloadId (nothing dispatched).</summary>
    NoTarget = 0,

    /// <summary>The command was delivered to at least one online instance and NONE of the matched instances failed a send
    /// (some may simply have had no live session — offline). The common bt "reached every online adapter" success.</summary>
    Delivered,

    /// <summary>Matched instances exist but NONE currently has a live session — every send hit NoSession (all offline).</summary>
    NoSession,

    /// <summary>At least one matched instance had a live session but its send FAILED (and none succeeded) — a hard fault,
    /// distinct from merely-offline, so a caller can retry rather than treat it as "nothing to do".</summary>
    SendFailed,

    /// <summary>A mixed fan-out: at least one instance was delivered AND at least one failed a live-session send. The
    /// caller sees it succeeded somewhere but should inspect <see cref="WorkloadCommandDispatch.Failed"/>.</summary>
    PartialDelivered,
}

/// <summary>users.push — push-device read/delete (PII).</summary>
public interface IPushDeviceAccess
{
    Task<IReadOnlyList<PushDeviceInfo>> GetPushDevicesAsync(Guid userId, CancellationToken ct);
    Task DeletePushDeviceAsync(Guid deviceId, CancellationToken ct);
}

/// <summary>workloads.command — how current this replica's replicated view of a workload instance is.
/// Resolves ONLY instances owned by the calling plugin instance.</summary>
public interface IWorkloadObservationView
{
    /// <summary>Availability, completeness and lag of this replica's view; never throws for an unknown
    /// instance (reports Unavailable).</summary>
    ValueTask<ObservationFreshness> GetFreshnessAsync(Guid instanceId, CancellationToken ct = default);

    /// <summary>Waits until this replica has applied everything the owner had assigned when the call started,
    /// or until <paramref name="timeout"/>.</summary>
    ValueTask<ObservationFreshness> CatchUpAsync(Guid instanceId, TimeSpan timeout, CancellationToken ct = default);

    /// <summary>Hints the owner to publish a checkpoint; lossy and rate-limited.</summary>
    ValueTask RequestCheckpointAsync(Guid instanceId, CancellationToken ct = default);
}

/// <summary>This replica's view of one instance. BehindOwner is Redis time now minus the owner's last
/// high-water refresh; null when Local or Unavailable.</summary>
public sealed record ObservationFreshness(
    ObservationAvailability Availability,
    bool Complete,
    TimeSpan? BehindOwner,
    bool OwnerPaused);

/// <summary>Where this replica's state for an instance comes from.</summary>
public enum ObservationAvailability
{
    /// <summary>Nothing is being replicated to this replica; treat it as a non-owner without replication. The
    /// default, so an unset value fails safe.</summary>
    Unavailable = 0,
    /// <summary>This replica holds the session.</summary>
    Local = 1,
    /// <summary>State arrives through replication.</summary>
    Replicated = 2,
}
