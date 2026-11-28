namespace Reeve.PluginAbstractions.Actions;

/// <summary>Contextual data for a plugin's <see cref="IInstanceActionFlow.SubmitAsync"/> call, scoped to a live
/// plugin instance and one <see cref="ActionId"/>.</summary>
public sealed class InstanceActionContext
{
    /// <summary>Unique identifier for this action-flow session.</summary>
    public required string FlowId { get; init; }

    /// <summary>The user who started the action flow.</summary>
    public required Guid UserId { get; init; }

    /// <summary>The plugin instance the action is scoped to.</summary>
    public required Guid PluginInstanceId { get; init; }

    /// <summary>The action identifier as registered on <see cref="IInstanceActionFlow.ActionId"/>.</summary>
    public required string ActionId { get; init; }

    /// <summary>Decrypted answers from prior steps, keyed by step id then field name. Valid ONLY for the duration
    /// of <c>SubmitAsync</c>.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> PriorStepAnswers { get; init; }

    /// <summary>Host services bound to this plugin instance. Once <c>SubmitAsync</c> returns, the cache, HTTP clients,
    /// MQTT and feed subscriptions are released; the audit sink and logger stay usable.</summary>
    public required IPluginHostServices HostServices { get; init; }
}
