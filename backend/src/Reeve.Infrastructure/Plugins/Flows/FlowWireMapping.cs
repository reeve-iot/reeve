using System.Text.Json;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Flows;

internal static class FlowWireMapping
{
    private static readonly JsonElement NullElement = JsonSerializer.SerializeToElement<string?>(null);

    public static FlowStepMode ToWire(ConfigFlowStepMode mode) =>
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

    public static FlowEndReason ToWire(ConfigFlowEndReason reason) =>
        reason switch
        {
            ConfigFlowEndReason.Aborted => FlowEndReason.Aborted,
            ConfigFlowEndReason.TimedOut => FlowEndReason.TimedOut,
            ConfigFlowEndReason.Expired => FlowEndReason.Expired,
            ConfigFlowEndReason.Failed => FlowEndReason.Failed,
            _ => throw Unmirrored("end reason", reason),
        };

    public static ConfigFlowContextWire ToWire(ConfigFlowContext context) =>
        new(
            context.FlowId,
            context.UserId,
            Prior(context.PriorStepAnswers),
            context.OAuth is { } oauth ? new OAuthWire(oauth.AccessToken, oauth.RefreshToken, oauth.ExpiresAtUtc, oauth.Scope) : null,
            context.PendingPluginInstanceId);

    public static RepairFlowContextWire ToWire(RepairFlowContext context) =>
        new(context.FlowId, context.UserId, context.PluginInstanceId, context.IssueId, Prior(context.PriorStepAnswers));

    public static ActionContextWire ToWire(InstanceActionContext context) =>
        new(context.FlowId, context.UserId, Prior(context.PriorStepAnswers));

    public static ConfigFlowStepMode ToSdk(FlowStepMode mode) =>
        mode switch
        {
            FlowStepMode.Form => ConfigFlowStepMode.Form,
            FlowStepMode.InfoMessage => ConfigFlowStepMode.InfoMessage,
            FlowStepMode.Polling => ConfigFlowStepMode.Polling,
            FlowStepMode.OAuth2 => ConfigFlowStepMode.OAuth2,
            FlowStepMode.Validate => ConfigFlowStepMode.Validate,
            FlowStepMode.ClientValue => ConfigFlowStepMode.ClientValue,
            _ => throw Unmirrored("step mode", mode),
        };

    public static ConfigFlowEndReason ToSdk(FlowEndReason reason) =>
        reason switch
        {
            FlowEndReason.Aborted => ConfigFlowEndReason.Aborted,
            FlowEndReason.TimedOut => ConfigFlowEndReason.TimedOut,
            FlowEndReason.Expired => ConfigFlowEndReason.Expired,
            FlowEndReason.Failed => ConfigFlowEndReason.Failed,
            _ => throw Unmirrored("end reason", reason),
        };

    public static ConfigFlowStep ToSdk(FlowStep step) =>
        new()
        {
            Id = StepId(step.Id, nameof(step.Id)),
            Title = step.Title,
            Description = step.Description,
            Mode = ToSdk(step.Mode),
            Fields = step.Fields,
            OAuthAuthorizationUrl = step.OAuthAuthorizationUrl,
            PollIntervalMs = step.PollIntervalMs,
            AllowBack = step.AllowBack,
            OAuth2Definition = step.OAuth2 is { } definition ? ToSdk(definition) : null,
            ClientValueKind = step.ClientValueKind,
            ClientValueHints = step.ClientValueHints,
        };

    public static ConfigFlowResult ToSdk(FlowResultWire result) =>
        result.Kind switch
        {
            FlowResultKind.Next => new ConfigFlowResult.NextStep(ToSdk(result.Step ?? throw Missing(result.Kind, nameof(result.Step)))),
            FlowResultKind.Finish => new ConfigFlowResult.Finish(FinalConfig(result.FinalConfig ?? throw Missing(result.Kind, nameof(result.FinalConfig)))),
            FlowResultKind.Retry => new ConfigFlowResult.Retry(PoolCallLimits.CutMessage(result.Message ?? throw Missing(result.Kind, nameof(result.Message)))),
            FlowResultKind.Error => new ConfigFlowResult.Error(PoolCallLimits.CutMessage(result.Message ?? throw Missing(result.Kind, nameof(result.Message)))),
            FlowResultKind.Poll => new ConfigFlowResult.Poll(
                StepId(result.StepId ?? throw Missing(result.Kind, nameof(result.StepId)), nameof(result.StepId)),
                result.IntervalMs ?? throw Missing(result.Kind, nameof(result.IntervalMs))),
            _ => throw Unmirrored("result kind", result.Kind),
        };

    private static OAuth2StepDefinition ToSdk(OAuth2Wire wire) =>
        new(
            Absolute(wire.AuthorizationEndpoint, nameof(wire.AuthorizationEndpoint)),
            Absolute(wire.TokenEndpoint, nameof(wire.TokenEndpoint)),
            wire.ClientId,
            wire.ClientSecret,
            wire.Scopes,
            wire.Pkce,
            wire.AdditionalAuthParams);

    public static IReadOnlyDictionary<string, JsonElement> Answers(IReadOnlyDictionary<string, object?> answers)
    {
        var carried = new Dictionary<string, JsonElement>(answers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in answers)
        {
            carried[key] = value switch
            {
                null => NullElement,
                string text => JsonSerializer.SerializeToElement(text),
                JsonElement element => element,
                _ => throw new InvalidOperationException(
                    $"The answer '{key}' is of type {value.GetType().FullName}, which does not cross to the pool; an answer is a string, null or a JSON element."),
            };
        }

        return carried;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> Prior(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> steps) =>
        steps.ToDictionary(step => step.Key, step => Answers(step.Value), StringComparer.Ordinal);

    private static Uri Absolute(string value, string member) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
            ? uri
            : throw PooledCallFailures.Malformed($"The OAuth2 definition's {member} is not an absolute URI.");

    private static Dictionary<string, object?> FinalConfig(IReadOnlyDictionary<string, JsonElement> values)
    {
        var config = new Dictionary<string, object?>(values.Count, StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            config[key] = PoolJsonValues.ToClr(value);
        }

        return config;
    }

    private static string StepId(string value, string member) =>
        value.Length <= PoolCallLimits.MaxErrorMessageLength
            ? value
            : throw PooledCallFailures.Malformed($"A flow step's {member} is longer than {PoolCallLimits.MaxErrorMessageLength} characters.");

    private static PooledPluginCallException Missing(FlowResultKind kind, string member) =>
        PooledCallFailures.Malformed($"A flow result of kind {kind} has no {member}.");

    private static InvalidOperationException Unmirrored<TEnum>(string what, TEnum value)
        where TEnum : struct, Enum =>
        new($"The {what} {value} has no mirror across the pool.");
}
