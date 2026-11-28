using System.ComponentModel.DataAnnotations;
using Reeve.Contracts.Validation;

namespace Reeve.Contracts;

/// <summary>Stable, machine-readable error codes for config-flow API responses, returned on the ProblemDetails
/// <c>extensions</c> bag so the UI can dispatch on a code instead of substring-matching the message.</summary>
public static class ConfigFlowErrorCodes
{
    /// <summary>The extensions key under which the code is written on ProblemDetails.</summary>
    public const string ErrorCodeExtensionKey = "errorCode";

    /// <summary>Returned on 410 Gone when a submit/abort references a flow that has been removed (TTL expiry,
    /// prior abort, or prior finish).</summary>
    public const string ConfigFlowExpired = "CONFIG_FLOW_EXPIRED";

    /// <summary>Returned on 503 when the process running a config or repair flow could not take a submit in
    /// time; the flow is kept and the client retries after <c>Retry-After</c>.</summary>
    public const string FlowOwnerBusy = "FLOW_OWNER_BUSY";

    /// <summary>Returned on 504 when the process running a flow took a submit and did not answer in time. It may still
    /// run the step, so the client does not repeat it on its own.</summary>
    public const string FlowOwnerNoAnswer = "FLOW_OWNER_NO_ANSWER";

    /// <summary>Returned on 503 when the flow's plugin type is installed but not loaded on the server that must run
    /// it yet. Nothing changed and the flow is kept; the client retries.</summary>
    public const string PluginTypeNotLoaded = "PLUGIN_TYPE_NOT_LOADED";
}

/// <summary>Request body for POST /api/plugins/config-flow/start.</summary>
public sealed record ConfigFlowStartRequest([StringLength(256)] [NoControlCharacters] string PluginTypeId);

/// <summary>Response body for POST /api/plugins/config-flow/start.</summary>
public sealed record ConfigFlowStartResponse(string FlowId, ConfigFlowStepDto Step);

/// <summary>Request body for POST /api/plugins/config-flow/{flowId}/submit.</summary>
public sealed record ConfigFlowSubmitRequest([StringLength(256)] [NoControlCharacters] string StepId, IReadOnlyDictionary<string, object?> Answers);

/// <summary>Response body for POST /api/plugins/config-flow/{flowId}/submit. Exactly one of the discriminant
/// fields (Step/Done/Retry/Error/Poll) is non-default.</summary>
public sealed class ConfigFlowSubmitResponse
{
    /// <summary>Next step to display. Non-null when the plugin returned NextStep.</summary>
    public ConfigFlowStepDto? Step { get; init; }

    /// <summary>True when the flow is complete and a PluginInstance has been created.</summary>
    public bool Done { get; init; }

    /// <summary>The id of the newly created PluginInstance. Non-null when Done=true.</summary>
    public Guid? PluginInstanceId { get; init; }

    /// <summary>Result payload of a completed plugin ACTION flow, null for config and options flows. Values may
    /// be one-time secrets, so clients should render this once and must not persist or log it.</summary>
    public IReadOnlyDictionary<string, object?>? ActionResult { get; init; }

    /// <summary>True when the plugin returned Retry (re-show the same step).</summary>
    public bool Retry { get; init; }

    /// <summary>True when the flow ended with a fatal error.</summary>
    public bool Error { get; init; }

    /// <summary>Human-readable message for Retry or Error responses.</summary>
    public string? Message { get; init; }

    /// <summary>True when the plugin returned Poll (client should wait and resubmit).</summary>
    public bool Poll { get; init; }

    /// <summary>Client polling interval in milliseconds. Non-null when Poll=true.</summary>
    public int? PollIntervalMs { get; init; }

    /// <summary>Step id to re-submit for polling. Non-null when Poll=true.</summary>
    public string? StepId { get; init; }
}

/// <summary>Wire representation of a config-flow step.</summary>
public sealed record ConfigFlowStepDto
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public required string Mode { get; init; }
    public IReadOnlyCollection<PluginConfigFieldResponse>? Fields { get; init; }
    public string? OAuthAuthorizationUrl { get; init; }
    public int? PollIntervalMs { get; init; }
    public bool AllowBack { get; init; }

    /// <summary>For a ClientValue step, the wire kind of the value the client supplies; null otherwise.</summary>
    public string? ClientValueKind { get; init; }

    /// <summary>For a ClientValue step, non-secret context for the client; null otherwise.</summary>
    public IReadOnlyDictionary<string, string>? ClientValueHints { get; init; }
}
