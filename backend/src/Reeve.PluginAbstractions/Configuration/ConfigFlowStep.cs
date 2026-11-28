namespace Reeve.PluginAbstractions.Configuration;

/// <summary>The mode that determines how the frontend renders and interacts with a config-flow step.</summary>
public enum ConfigFlowStepMode
{
    /// <summary>A form rendered from <see cref="ConfigFlowStep.Fields"/>.</summary>
    Form,

    /// <summary>A read-only information card with a "Continue" button.</summary>
    InfoMessage,

    /// <summary>A polling step: the frontend polls the submit endpoint until the server returns a non-Poll
    /// result.</summary>
    Polling = 3,

    /// <summary>An OAuth 2.0 client step: the plugin only declares the definition, and the HOST owns the state,
    /// PKCE values, callback, code exchange and token storage.</summary>
    OAuth2,

    /// <summary>A single-shot auto-submit step for fast validation probes: SubmitAsync is called exactly once,
    /// with no user interaction.</summary>
    Validate,

    /// <summary>A step the plugin cannot fill from a form: a client that has the capability named by the flow's
    /// <c>RequiredClientCapability</c> supplies one secret value, which the host treats as sensitive.</summary>
    ClientValue,
}

/// <summary>An immutable description of one step in a multi-step config flow. Use the static factory methods,
/// which construct validated instances.</summary>
public sealed record ConfigFlowStep
{
    /// <summary>Unique identifier for this step within the flow, used to route answers back to the correct handler.</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable title shown in the stepper header.</summary>
    public required string Title { get; init; }

    /// <summary>Optional additional description text shown below the title.</summary>
    public string? Description { get; init; }

    /// <summary>The rendering mode for this step.</summary>
    public required ConfigFlowStepMode Mode { get; init; }

    /// <summary>Fields rendered in Form mode. Null or empty for non-Form modes.</summary>
    public IReadOnlyCollection<PluginConfigField>? Fields { get; init; }

    /// <summary>Authorization URL the host derives for an <see cref="ConfigFlowStepMode.OAuth2"/> step; the frontend
    /// opens it in a popup. Null for other modes.</summary>
    public string? OAuthAuthorizationUrl { get; init; }

    /// <summary>Polling interval in milliseconds. The client MUST NOT poll faster than this value.</summary>
    public int? PollIntervalMs { get; init; }

    /// <summary>Shows a Back button. Defaults to forward-only, and Back is honoured only when the server
    /// explicitly allows it.</summary>
    public bool AllowBack { get; init; } = false;

    /// <summary>Consumed SERVER-side to derive the authorisation URL, state and PKCE values. Never sent to the
    /// browser — the client only ever sees <see cref="OAuthAuthorizationUrl"/>.</summary>
    public OAuth2StepDefinition? OAuth2Definition { get; init; }

    /// <summary>The wire kind of the value a <see cref="ConfigFlowStepMode.ClientValue"/> step asks the client for.
    /// Opaque to the host; the plugin and the client agree on it. Null for other modes.</summary>
    public string? ClientValueKind { get; init; }

    /// <summary>Non-secret context the client may use to fulfil a <see cref="ConfigFlowStepMode.ClientValue"/>
    /// step. Never put the value or any secret here: it is returned to every client. Null for other modes.</summary>
    public IReadOnlyDictionary<string, string>? ClientValueHints { get; init; }

    /// <summary>Creates a Form step. <paramref name="fields"/> must not be null.</summary>
    public static ConfigFlowStep Form(string id, string title, IReadOnlyCollection<PluginConfigField> fields,
        string? description = null, bool allowBack = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(fields);
        return new ConfigFlowStep { Id = id, Title = title, Description = description, Mode = ConfigFlowStepMode.Form, Fields = fields, AllowBack = allowBack };
    }

    /// <summary>Creates an InfoMessage step: a content card with a Continue button.</summary>
    public static ConfigFlowStep InfoMessage(string id, string title, string? description = null, bool allowBack = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return new ConfigFlowStep { Id = id, Title = title, Description = description, Mode = ConfigFlowStepMode.InfoMessage, AllowBack = allowBack };
    }

    /// <summary>The HOST resolves <paramref name="definition"/> to an authorisation URL at runtime, generating
    /// the state and PKCE values and persisting them with a short TTL.</summary>
    public static ConfigFlowStep OAuth2(string id, string title, OAuth2StepDefinition definition,
        string? description = null, bool allowBack = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(definition);
        return new ConfigFlowStep
        {
            Id = id,
            Title = title,
            Description = description,
            Mode = ConfigFlowStepMode.OAuth2,
            OAuth2Definition = definition,
            AllowBack = allowBack,
        };
    }

    /// <summary>Creates a Polling step. <paramref name="pollIntervalMs"/> is the MINIMUM client interval.</summary>
    public static ConfigFlowStep Polling(string id, string title, int pollIntervalMs,
        string? description = null, bool allowBack = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        if (pollIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(pollIntervalMs), "Poll interval must be positive.");
        return new ConfigFlowStep { Id = id, Title = title, Description = description, Mode = ConfigFlowStepMode.Polling, PollIntervalMs = pollIntervalMs, AllowBack = allowBack };
    }

    /// <summary>Creates a Validate step the frontend auto-submits on render, for fast single-shot probes that do
    /// not need a manual Continue click.</summary>
    public static ConfigFlowStep Validate(string id, string title, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return new ConfigFlowStep { Id = id, Title = title, Description = description, Mode = ConfigFlowStepMode.Validate };
    }

    /// <summary>Creates a ClientValue step: the answer is the single sensitive field <c>value</c>, which reaches
    /// <c>SubmitAsync</c> as a <see cref="string"/>. <paramref name="kind"/> is an opaque wire string.</summary>
    public static ConfigFlowStep ClientValue(string id, string title, string kind,
        IReadOnlyDictionary<string, string>? hints = null, string? description = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        return new ConfigFlowStep
        {
            Id = id,
            Title = title,
            Description = description,
            Mode = ConfigFlowStepMode.ClientValue,
            ClientValueKind = kind,
            ClientValueHints = hints,
        };
    }
}
