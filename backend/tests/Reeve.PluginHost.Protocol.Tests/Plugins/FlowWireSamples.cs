using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Protocol.Tests.Plugins;

internal static class FlowWireSamples
{
    public const string Marker = "flow-marker-value-9f3a";

    private static readonly Guid UserId = Guid.Parse("5d0c7a1e-3b24-4f8e-9a61-2c7e8b4d1f03");
    private static readonly Guid BindingId = Guid.Parse("7c1e2f90-5a3b-4d68-8e47-0f9a6b2d3c15");
    private static readonly Guid InstanceId = Guid.Parse("0b9f6c34-8e1a-4d52-a7c3-5e2d9b1f4a68");
    private static readonly DateTimeOffset At = new(2026, 12, 2, 9, 15, 0, TimeSpan.Zero);

    public static Dictionary<string, (object Value, JsonTypeInfo Info)> Entries()
    {
        var entries = new Dictionary<string, (object, JsonTypeInfo)>();
        var json = PoolPluginJson.Default;
        void Add<T>(string label, T value, JsonTypeInfo<T> info)
            where T : notnull =>
            entries.Add($"{typeof(T).Name}/{label}", (value, info));

        var oauth2 = new OAuth2Wire(
            "https://login.example/authorize",
            "https://login.example/token",
            "client-1",
            Marker,
            ["read", "write"],
            true,
            new Dictionary<string, string> { ["prompt"] = Marker });
        var form = new FlowStep(
            "start",
            "Start",
            "Describe",
            FlowStepMode.Form,
            [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, Marker, null)],
            null,
            null,
            true,
            null,
            null,
            null);
        var oauthStep = form with { Id = "login", Mode = FlowStepMode.OAuth2, Fields = null, OAuth2 = oauth2, AllowBack = false };
        var polling = form with { Id = "wait", Mode = FlowStepMode.Polling, Fields = null, PollIntervalMs = 1500 };
        var clientValue = form with { Id = "scan", Mode = FlowStepMode.ClientValue, Fields = null, ClientValueKind = "qr", ClientValueHints = new Dictionary<string, string> { ["hint"] = "front" } };
        var answers = new Dictionary<string, JsonElement>
        {
            ["password"] = JsonSerializer.SerializeToElement(Marker),
            ["count"] = JsonSerializer.SerializeToElement(3),
            ["none"] = JsonSerializer.SerializeToElement<string?>(null),
            ["object"] = JsonElement.Parse($$"""{"inner":"{{Marker}}"}"""),
        };
        var prior = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>> { ["start"] = answers, ["empty"] = new Dictionary<string, JsonElement>() };
        var token = new OAuthWire(Marker, Marker + "-refresh", At, "read");
        var configContext = new ConfigFlowContextWire("flow-1", UserId, prior, token, InstanceId);
        var repairContext = new RepairFlowContextWire("flow-2", UserId, InstanceId, Guid.Parse("a1b2c3d4-0000-4000-8000-000000000001"), prior);
        var actionContext = new ActionContextWire("flow-3", UserId, prior);

        Add("populated", oauth2, json.OAuth2Wire);
        Add("minimal", oauth2 with { Scopes = [], Pkce = false, AdditionalAuthParams = null }, json.OAuth2Wire);
        Add("form", form, json.FlowStep);
        Add("oauth2", oauthStep, json.FlowStep);
        Add("polling", polling, json.FlowStep);
        Add("client-value", clientValue, json.FlowStep);
        Add("populated", new FlowStepAnswer(form), json.FlowStepAnswer);
        Add("none", new FlowStepAnswer(null), json.FlowStepAnswer);
        Add("next", new FlowResultWire(FlowResultKind.Next, oauthStep, null, null, null, null), json.FlowResultWire);
        Add("finish", new FlowResultWire(FlowResultKind.Finish, null, answers, null, null, null), json.FlowResultWire);
        Add("retry", new FlowResultWire(FlowResultKind.Retry, null, null, Marker, null, null), json.FlowResultWire);
        Add("error", new FlowResultWire(FlowResultKind.Error, null, null, Marker, null, null), json.FlowResultWire);
        Add("poll", new FlowResultWire(FlowResultKind.Poll, null, null, null, "wait", 1500), json.FlowResultWire);
        Add("populated", token, json.OAuthWire);
        Add("no-refresh", token with { RefreshToken = null }, json.OAuthWire);
        Add("populated", configContext, json.ConfigFlowContextWire);
        Add("fresh", new ConfigFlowContextWire("flow-1", UserId, new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(), null, null), json.ConfigFlowContextWire);
        Add("populated", repairContext, json.RepairFlowContextWire);
        Add("populated", actionContext, json.ActionContextWire);
        Add("populated", new ConfigSubmitRequest("start", answers, configContext), json.ConfigSubmitRequest);
        Add("populated", new FlowEndedRequest("flow-1", FlowEndReason.TimedOut), json.FlowEndedRequest);
        Add("populated", new RepairStartRequest("fixture-repair"), json.RepairStartRequest);
        Add("populated", new RepairSubmitRequest("fixture-repair", "start", answers, repairContext), json.RepairSubmitRequest);
        Add("populated", new ActionStartRequest(InstanceId, "pair"), json.ActionStartRequest);
        Add("populated", new ActionSubmitRequest(InstanceId, "pair", "start", answers, actionContext), json.ActionSubmitRequest);
        Add("populated", new ActionEndedRequest(InstanceId, "pair", "flow-3", FlowEndReason.Expired), json.ActionEndedRequest);
        var grant = new ScopeGrant("reeve.demo", "lib/net11.0/demo.dll", "ab12", "replica", ["network"], false, ["Light"], 2, ["devices"], null, 10_000, "digest");
        var homed = new StepScope(BindingId, "replica-a", "incarnation-1", grant);
        Add("homed", homed, json.StepScope);
        Add("homeless", new StepScope(BindingId, null, null, grant), json.StepScope);
        Add("populated", new InstanceRepairStartRequest(InstanceId, "reeve.demo", new RepairStartRequest("fixture-repair")), json.InstanceRepairStartRequest);
        Add("populated", new InstanceRepairSubmitRequest(InstanceId, "reeve.demo", new RepairSubmitRequest("fixture-repair", "start", answers, repairContext), homed), json.InstanceRepairSubmitRequest);
        Add("populated", new InstanceActionSubmitRequest(InstanceId, new ActionSubmitRequest(InstanceId, "pair", "start", answers, actionContext), homed), json.InstanceActionSubmitRequest);
        Add("populated", new InstanceRepairStartAnswer(new FlowStepAnswer(form)), json.InstanceRepairStartAnswer);
        Add("none", new InstanceRepairStartAnswer(null), json.InstanceRepairStartAnswer);
        Add("populated", new InstanceRepairSubmitAnswer(new FlowResultWire(FlowResultKind.Retry, null, null, Marker, null, null)), json.InstanceRepairSubmitAnswer);
        Add("none", new InstanceRepairSubmitAnswer(null), json.InstanceRepairSubmitAnswer);
        return entries;
    }
}
