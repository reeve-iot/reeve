using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Types;

internal static class FlowAnswers
{
    public static object? Value(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.Clone(),
        };

    public static IReadOnlyDictionary<string, object?> Answers(IReadOnlyDictionary<string, JsonElement> answers) =>
        answers.ToDictionary(pair => pair.Key, pair => Value(pair.Value), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Prior(IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> steps) =>
        steps.ToDictionary(step => step.Key, step => Answers(step.Value), StringComparer.Ordinal);

    public static OAuthCallbackResult? OAuth(OAuthWire? wire) =>
        wire is null ? null : new OAuthCallbackResult(wire.AccessToken, wire.RefreshToken, wire.ExpiresAtUtc, wire.Scope);

    public static ConfigFlowEndReason EndReason(FlowEndReason reason) =>
        reason switch
        {
            FlowEndReason.Aborted => ConfigFlowEndReason.Aborted,
            FlowEndReason.TimedOut => ConfigFlowEndReason.TimedOut,
            FlowEndReason.Expired => ConfigFlowEndReason.Expired,
            FlowEndReason.Failed => ConfigFlowEndReason.Failed,
            _ => throw Unmirrored("end reason", reason),
        };

    public static FlowStepMode Mode(ConfigFlowStepMode mode) =>
        mode switch
        {
            ConfigFlowStepMode.Form => FlowStepMode.Form,
            ConfigFlowStepMode.InfoMessage => FlowStepMode.InfoMessage,
            ConfigFlowStepMode.Polling => FlowStepMode.Polling,
            ConfigFlowStepMode.OAuth2 => FlowStepMode.OAuth2,
            ConfigFlowStepMode.Validate => FlowStepMode.Validate,
            ConfigFlowStepMode.ClientValue => FlowStepMode.ClientValue,
            _ => throw Unmirrored("step mode", mode),
        };

    public static FlowStep Step(ConfigFlowStep step) =>
        new(
            step.Id,
            step.Title,
            step.Description,
            Mode(step.Mode),
            step.Fields?.ToArray(),
            step.OAuthAuthorizationUrl,
            step.PollIntervalMs,
            step.AllowBack,
            step.OAuth2Definition is { } definition ? OAuth2(definition) : null,
            step.ClientValueKind,
            step.ClientValueHints);

    public static FlowResultWire Result(ConfigFlowResult? result) =>
        result switch
        {
            ConfigFlowResult.NextStep next => new FlowResultWire(FlowResultKind.Next, Step(next.Step), null, null, null, null),
            ConfigFlowResult.Finish finish => new FlowResultWire(FlowResultKind.Finish, null, FinalConfig(finish.FinalConfig), null, null, null),
            ConfigFlowResult.Retry retry => new FlowResultWire(FlowResultKind.Retry, null, null, retry.Message, null, null),
            ConfigFlowResult.Error error => new FlowResultWire(FlowResultKind.Error, null, null, error.Message, null, null),
            ConfigFlowResult.Poll poll => new FlowResultWire(FlowResultKind.Poll, null, null, null, poll.StepId, poll.IntervalMs),
            _ => throw new PoolCallException(
                PluginCallCodes.ValueNotCarried,
                $"The flow step answered {(result is null ? "no result" : "a result of type " + result.GetType().FullName)}, which the pool does not carry."),
        };

    private static OAuth2Wire OAuth2(OAuth2StepDefinition definition) =>
        new(
            Absolute(definition.AuthorizationEndpoint, nameof(OAuth2StepDefinition.AuthorizationEndpoint)),
            Absolute(definition.TokenEndpoint, nameof(OAuth2StepDefinition.TokenEndpoint)),
            definition.ClientId,
            definition.ClientSecret,
            definition.Scopes,
            definition.Pkce,
            definition.AdditionalAuthParams);

    private static string Absolute(Uri uri, string member) =>
        uri.IsAbsoluteUri
            ? uri.AbsoluteUri
            : throw new PoolCallException(PluginCallCodes.ValueNotCarried, $"The OAuth2 definition's {member} is not an absolute URI.");

    private static Dictionary<string, JsonElement> FinalConfig(IReadOnlyDictionary<string, object?> values) =>
        values.ToDictionary(pair => pair.Key, pair => Carried(pair.Key, pair.Value), StringComparer.Ordinal);

    private static JsonElement Carried(string key, object? value)
    {
        try
        {
            return PluginValues.ToElement(value);
        }
        catch (PoolCallException exception) when (exception.Code == PluginCallCodes.ValueNotCarried)
        {
            throw new PoolCallException(
                PluginCallCodes.ValueNotCarried,
                PoolCallLimits.CutMessage($"A final configuration value of type {value?.GetType().FullName} cannot be carried as JSON; its key is '{key}'."));
        }
    }

    private static PoolCallException Unmirrored<TEnum>(string what, TEnum value)
        where TEnum : struct, Enum =>
        new(PluginCallCodes.ValueNotCarried, $"The {what} {value} has no mirror on the wire.");
}
