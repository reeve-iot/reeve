namespace Reeve.Adapters.Protocol.Session.Client;

/// <summary>Configuration for a <see cref="WorkloadSessionClient"/>, sourced from the per-workload secret and
/// bootstrap env, plus the instance identity and protocol range the HELLO frame carries.</summary>
public sealed class WorkloadSessionOptions
{
    /// <summary>The gateway WebSocket URL. <c>wss://</c> is required in rendered artifacts; <c>ws://</c> is
    /// tolerated only for local and test transports.</summary>
    public required Uri GatewayUrl { get; init; }

    /// <summary>The per-instance gateway credential <c>REEVE_WORKLOAD_TOKEN</c> (<c>rwt_…</c>), sent as a bearer header only.</summary>
    public required string WorkloadToken { get; init; }

    /// <summary>The instance id claimed in HELLO. It MUST equal the GUID embedded in <see cref="GatewayUrl"/>
    /// and the token's bound instance, or the gateway closes the socket.</summary>
    public required string InstanceId { get; init; }

    /// <summary>The adapter's application version, echoed in HELLO and read by the HealthGate.</summary>
    public required string AppVersion { get; init; }

    /// <summary>The spec hash echoed in HELLO, which is the HealthGate's identity anchor.</summary>
    public required string SpecHash { get; init; }

    /// <summary>The protocol range this sidecar speaks natively, carried in HELLO.</summary>
    public ProtocolRange Protocol { get; init; } = new(ProtocolConstants.Version, ProtocolConstants.Version);

    /// <summary>Optional API-schema tag echoed in HELLO (<c>apiSchema</c>).</summary>
    public string? ApiSchema { get; init; }

    /// <summary>The backend's externally-reachable base URL, used only by a workload whose manifest declares
    /// <c>privileges.callsBackendRest</c>. Null when the sidecar only speaks the WS gateway.</summary>
    public string? BackendBaseUrl { get; init; }

    /// <summary>Reconnect base delay.</summary>
    public TimeSpan BackoffBaseDelay { get; init; } = ReconnectBackoff.DefaultBaseDelay;

    /// <summary>Reconnect delay cap. A session that served at least this long, or one the gateway ended with a
    /// CLOSE frame after the handshake, resets the backoff to its base delay. One that drops sooner keeps climbing,
    /// so a server that keeps dropping fresh sessions is retried no faster than the backoff allows.</summary>
    public TimeSpan BackoffMaxDelay { get; init; } = ReconnectBackoff.DefaultMaxDelay;

    /// <summary>The clock that times a session against <see cref="BackoffMaxDelay"/>.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>How long to wait for the server's HELLO_ACK before treating the attempt as failed.</summary>
    public TimeSpan HelloAckTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>De-dup window size for inbound frames; delivery is at-least-once and consumers de-dupe on messageId.</summary>
    public int DeduplicatorCapacity { get; init; } = MessageDeduplicator.DefaultCapacity;

    /// <summary>How many inbound COMMANDs may run at once. Handlers run off the receive loop and their duration
    /// is owner-controlled and unbounded, so this is the only backstop on work in flight per session.</summary>
    public int MaxConcurrentCommands { get; init; } = 8;

    /// <summary>The bootstrap env-var names, centralised so the reader and docs never drift.</summary>
    public static class EnvVars
    {
        public const string GatewayUrl = "REEVE_GATEWAY_URL";
        public const string WorkloadToken = "REEVE_WORKLOAD_TOKEN";
        public const string SpecHash = "REEVE_SPEC_HASH";
        public const string InstanceId = "REEVE_INSTANCE_ID";
        public const string AppVersion = "REEVE_APP_VERSION";
        public const string ApiSchema = "REEVE_API_SCHEMA";

        /// <summary>The backend's externally-reachable base URL, the sidecar-to-backend REST base.</summary>
        public const string BackendBaseUrl = "REEVE_BACKEND_URL";
    }
}
