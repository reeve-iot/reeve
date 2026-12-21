using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class FlowTargets
{
    public const string ConfigStart = "plugin.config.start";
    public const string ConfigSubmit = "plugin.config.submit";
    public const string ConfigEnded = "plugin.config.ended";
    public const string RepairStart = "plugin.repair.start";
    public const string RepairSubmit = "plugin.repair.submit";
    public const string ActionStart = "plugin.action.start";
    public const string ActionSubmit = "plugin.action.submit";
    public const string ActionEnded = "plugin.action.ended";
    public const string InstanceRepairStart = "plugin.instance.repair.start";
    public const string InstanceRepairSubmit = "plugin.instance.repair.submit";
    public const string InstanceActionSubmit = "plugin.instance.action.submit";
}

[JsonConverter(typeof(StrictStringEnumConverter<FlowStepMode>))]
public enum FlowStepMode
{
    Form,
    InfoMessage,
    Polling,
    OAuth2,
    Validate,
    ClientValue,
}

[JsonConverter(typeof(StrictStringEnumConverter<FlowEndReason>))]
public enum FlowEndReason
{
    Aborted,
    TimedOut,
    Expired,
    Failed,
}

[JsonConverter(typeof(StrictStringEnumConverter<FlowResultKind>))]
public enum FlowResultKind
{
    Next,
    Finish,
    Retry,
    Error,
    Poll,
}

public sealed record OAuth2Wire(
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string ClientId,
    string ClientSecret,
    IReadOnlyList<string> Scopes,
    bool Pkce,
    IReadOnlyDictionary<string, string>? AdditionalAuthParams)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("AuthorizationEndpoint = ").Append(AuthorizationEndpoint)
            .Append(", TokenEndpoint = ").Append(TokenEndpoint)
            .Append(", ClientId = ").Append(ClientId)
            .Append(", ClientSecret = ***")
            .Append(", Scopes = ").Append(Scopes.Count)
            .Append(", Pkce = ").Append(Pkce)
            .Append(", AdditionalAuthParams = ").Append(FlowWirePrint.Names(AdditionalAuthParams?.Keys));
        return true;
    }
}

public sealed record FlowStep(
    string Id,
    string Title,
    string? Description,
    FlowStepMode Mode,
    IReadOnlyList<PluginConfigField>? Fields,
    string? OAuthAuthorizationUrl,
    int? PollIntervalMs,
    bool AllowBack,
    OAuth2Wire? OAuth2,
    string? ClientValueKind,
    IReadOnlyDictionary<string, string>? ClientValueHints)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Id = ").Append(Id)
            .Append(", Mode = ").Append(Mode)
            .Append(", Fields = ").Append(Fields?.Count ?? 0)
            .Append(", OAuth2 = ").Append(OAuth2 is null ? "null" : "***")
            .Append(", ClientValueHints = ").Append(FlowWirePrint.Names(ClientValueHints?.Keys));
        return true;
    }
}

public sealed record FlowStepAnswer(FlowStep? Step);

public sealed record FlowResultWire(
    FlowResultKind Kind,
    FlowStep? Step,
    IReadOnlyDictionary<string, JsonElement>? FinalConfig,
    string? Message,
    string? StepId,
    int? IntervalMs)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("Kind = ").Append(Kind)
            .Append(", Step = ").Append(Step?.Id ?? "null")
            .Append(", FinalConfig = ").Append(FlowWirePrint.Names(FinalConfig?.Keys))
            .Append(", StepId = ").Append(StepId ?? "null")
            .Append(", IntervalMs = ").Append(IntervalMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null");
        return true;
    }
}

public sealed record OAuthWire(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAtUtc, string Scope)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("AccessToken = ***")
            .Append(", RefreshToken = ").Append(RefreshToken is null ? "null" : "***")
            .Append(", ExpiresAtUtc = ").Append(ExpiresAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture))
            .Append(", Scope = ").Append(Scope);
        return true;
    }
}

public sealed record ConfigFlowContextWire(
    string FlowId,
    Guid UserId,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> PriorStepAnswers,
    OAuthWire? OAuth,
    Guid? PendingPluginInstanceId)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("FlowId = ").Append(FlowId)
            .Append(", UserId = ").Append(UserId)
            .Append(", PriorStepAnswers = ").Append(FlowWirePrint.Prior(PriorStepAnswers))
            .Append(", OAuth = ").Append(OAuth is null ? "null" : "***")
            .Append(", PendingPluginInstanceId = ").Append(PendingPluginInstanceId?.ToString() ?? "null");
        return true;
    }
}

public sealed record RepairFlowContextWire(
    string FlowId,
    Guid UserId,
    Guid PluginInstanceId,
    Guid IssueId,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> PriorStepAnswers)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("FlowId = ").Append(FlowId)
            .Append(", UserId = ").Append(UserId)
            .Append(", PluginInstanceId = ").Append(PluginInstanceId)
            .Append(", IssueId = ").Append(IssueId)
            .Append(", PriorStepAnswers = ").Append(FlowWirePrint.Prior(PriorStepAnswers));
        return true;
    }
}

public sealed record ActionContextWire(
    string FlowId,
    Guid UserId,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> PriorStepAnswers)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("FlowId = ").Append(FlowId)
            .Append(", UserId = ").Append(UserId)
            .Append(", PriorStepAnswers = ").Append(FlowWirePrint.Prior(PriorStepAnswers));
        return true;
    }
}

public sealed record ConfigSubmitRequest(string StepId, IReadOnlyDictionary<string, JsonElement> Answers, ConfigFlowContextWire Context)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("StepId = ").Append(StepId)
            .Append(", Answers = ").Append(FlowWirePrint.Names(Answers.Keys))
            .Append(", Context = ").Append(Context);
        return true;
    }
}

public sealed record FlowEndedRequest(string FlowId, FlowEndReason Reason);

public sealed record RepairStartRequest(string RepairFlowId);

public sealed record RepairSubmitRequest(string RepairFlowId, string StepId, IReadOnlyDictionary<string, JsonElement> Answers, RepairFlowContextWire Context)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("RepairFlowId = ").Append(RepairFlowId)
            .Append(", StepId = ").Append(StepId)
            .Append(", Answers = ").Append(FlowWirePrint.Names(Answers.Keys))
            .Append(", Context = ").Append(Context);
        return true;
    }
}

public sealed record StepScope(Guid BindingId, string? HomeReplicaId, string? HomeIncarnation, ScopeGrant Grant)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("BindingId = ").Append(BindingId);
        return true;
    }
}

public sealed record InstanceRepairStartRequest(Guid InstanceId, string PluginTypeId, RepairStartRequest Start);

public sealed record InstanceRepairSubmitRequest(Guid InstanceId, string PluginTypeId, RepairSubmitRequest Submit, StepScope Scope);

public sealed record InstanceActionSubmitRequest(Guid InstanceId, ActionSubmitRequest Submit, StepScope Scope);

public sealed record InstanceRepairStartAnswer(FlowStepAnswer? Answer);

public sealed record InstanceRepairSubmitAnswer(FlowResultWire? Result);

public sealed record ActionStartRequest(Guid InstanceId, string ActionId);

public sealed record ActionSubmitRequest(Guid InstanceId, string ActionId, string StepId, IReadOnlyDictionary<string, JsonElement> Answers, ActionContextWire Context)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder
            .Append("InstanceId = ").Append(InstanceId)
            .Append(", ActionId = ").Append(ActionId)
            .Append(", StepId = ").Append(StepId)
            .Append(", Answers = ").Append(FlowWirePrint.Names(Answers.Keys))
            .Append(", Context = ").Append(Context);
        return true;
    }
}

public sealed record ActionEndedRequest(Guid InstanceId, string ActionId, string FlowId, FlowEndReason Reason);

internal static class FlowWirePrint
{
    public static string Names(IEnumerable<string>? names) =>
        names is null ? "null" : "[" + string.Join(", ", names) + "]";

    public static string Prior(IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> steps) =>
        "[" + string.Join(", ", steps.Select(step => step.Key + Names(step.Value.Keys))) + "]";
}
