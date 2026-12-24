using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace NativePluginTwin;

public sealed partial class TwinPlugin : IInstanceActionFlowProvider
{
    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows =>
        OfMenu<IInstanceActionFlow>(new TwinActionFlow("pair", null), new TwinActionFlow("scan", "camera"));

    private void RegisterRefreshContext()
    {
        switch (config.GetValueOrDefault("oauth"))
        {
            case null:
                break;
            case "fail":
                throw new InvalidOperationException("The client is unknown.");
            case var client:
                OAuthRefreshContextRegistry.Register(instanceId, new OAuthRefreshContext("https://auth.example/token", client, "secret"));
                break;
        }
    }
}

public sealed partial class TwinFactory : IConfigFlowFactory, IRepairFlowFactory
{
    public ConfigFlowStep? StartStep => TwinSteps.Named("form");

    public IReadOnlyCollection<IRepairFlow> RepairFlows { get; } = [new TwinRepairFlow("reconnect"), new TwinRepairFlow("broken")];

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
        TwinSteps.SubmitAsync(
            stepId,
            answers,
            new { context.FlowId, context.UserId, stepId, answers, context.PriorStepAnswers, context.OAuth, context.PendingPluginInstanceId },
            context.HostServices,
            ct);

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) => TwinSteps.EndedAsync(flowId, reason);
}

public sealed class TwinRepairFlow(string id) : IRepairFlow
{
    public string RepairFlowId => id;

    public ConfigFlowStep StartStep => id == "broken"
        ? throw new InvalidOperationException("The repair cannot start.")
        : ConfigFlowStep.InfoMessage("intro", $"Repair {id}", "Press next.");

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, RepairFlowContext context, CancellationToken cancellationToken) =>
        TwinSteps.SubmitAsync(
            stepId,
            answers,
            new { context.RepairFlowId, context.FlowId, context.UserId, context.PluginInstanceId, context.IssueId, stepId, answers, context.PriorStepAnswers },
            context.HostServices,
            cancellationToken);
}

public sealed class TwinActionFlow(string id, string? capability) : IInstanceActionFlow
{
    public string ActionId => id;

    public string Label => $"Action {id}";

    public string? RequiredClientCapability => capability;

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage("intro", $"Action {id}");

    public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, InstanceActionContext context, CancellationToken cancellationToken) =>
        TwinSteps.SubmitAsync(
            stepId,
            answers,
            new { context.ActionId, context.FlowId, context.UserId, stepId, answers, context.PriorStepAnswers },
            context.HostServices,
            cancellationToken);

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken) => TwinSteps.EndedAsync(flowId, reason);
}

internal static class TwinSteps
{
    private static readonly JsonSerializerOptions Members = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static ConfigFlowStep Named(string id) => id switch
    {
        "form" => ConfigFlowStep.Form(
            "form",
            "Fill in",
            [
                new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, "192.0.2.1", "The address"),
                new PluginConfigField("key", "Key", PluginConfigFieldType.Password, false, true, null, null),
                new PluginConfigField("mode", "Mode", PluginConfigFieldType.Select, false, false, "a", null)
                {
                    Options = [new PluginConfigFieldOption("a", "First"), new PluginConfigFieldOption("b", "Second")],
                },
            ],
            "All of them",
            true),
        "info" => ConfigFlowStep.InfoMessage("info", "Read this", "Grüße, 日本 <b>"),
        "polling" => ConfigFlowStep.Polling("polling", "Wait", 1500),
        "validate" => ConfigFlowStep.Validate("validate", "Check"),
        "client" => ConfigFlowStep.ClientValue("client", "Scan", "qr-code", new Dictionary<string, string> { ["formats"] = "qr" }),
        "oauth" => ConfigFlowStep.OAuth2(
            "oauth",
            "Sign in",
            new OAuth2StepDefinition(
                new Uri("https://auth.example/authorize"),
                new Uri("https://auth.example/token?x=1"),
                "client",
                "secret",
                ["read", "write"],
                false,
                new Dictionary<string, string> { ["prompt"] = "consent" })),
        "oauth-relative" => ConfigFlowStep.OAuth2(
            "oauth",
            "Sign in",
            new OAuth2StepDefinition(new Uri("/authorize", UriKind.Relative), new Uri("https://auth.example/token"), "client", "secret", [])),
        _ => throw new ArgumentException($"There is no step '{id}'."),
    };

    public static async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, object seen, IPluginHostServices host, CancellationToken cancellationToken)
    {
        switch (stepId)
        {
            case "echo":
                return new ConfigFlowResult.Finish(new Dictionary<string, object?> { ["seen"] = JsonSerializer.SerializeToElement(Sorted(JsonSerializer.SerializeToNode(seen, Members))) });
            case "values":
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>
                {
                    ["list"] = JsonElement.Parse("""[1,"b"]"""),
                    ["none"] = null,
                    ["number"] = 1.5,
                    ["object"] = JsonElement.Parse("""{"x":null}"""),
                    ["text"] = "a",
                    ["yes"] = true,
                });
            case "empty":
                return new ConfigFlowResult.Finish(new Dictionary<string, object?>());
            case "next":
                return new ConfigFlowResult.NextStep(Named((string)answers["step"]!));
            case "retry":
                return new ConfigFlowResult.Retry("Try again");
            case "error":
                return new ConfigFlowResult.Error("Not possible");
            case "poll":
                return new ConfigFlowResult.Poll("polling", 250);
            case "log":
                host.Logger.LogInformation("In a step");
                return new ConfigFlowResult.Retry("Logged");
            case "report":
                await host.DeviceEvents.DeviceAvailabilityChangedAsync("lamp-1", false, cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.discovered":
                await host.DeviceEvents.DeviceDiscoveredAsync(new DiscoveredLightDevice("lamp-2", "Lamp", null, new DiscoveredToggleFeature("isOn", "Power", true)), cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.removed":
                await host.DeviceEvents.DeviceRemovedAsync("lamp-1", cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.state":
                await host.DeviceEvents.DeviceStateChangedAsync(
                    "lamp-1",
                    new LightDevice(Guid.Empty, "lamp-1", "Lamp", true, null, true) { ReportedKeys = new HashSet<string> { "isOn" } },
                    """{"on":1}""",
                    cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.capabilities":
                await host.DeviceEvents.DeviceCapabilitiesChangedAsync("lamp-1", new CapabilityAvailabilityDescriptor(DeviceType.Light, []), cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.availability":
                await host.DeviceEvents.DeviceAvailabilityChangedAsync("lamp-1", true, cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "device.event":
                await host.DeviceEvents.DeviceEventOccurredAsync(
                    "lamp-1",
                    new DeviceEventOccurredEvent(Guid.Empty, "button", new DeviceEventPayload(ButtonIndex: 1), DateTimeOffset.UnixEpoch),
                    cancellationToken: cancellationToken);
                return new ConfigFlowResult.Retry("Reported");
            case "rights":
                return new ConfigFlowResult.Retry(JsonSerializer.Serialize(host.GrantedPermissions));
            case "wait":
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException();
            case "argument":
                throw new ArgumentException("A bad argument");
            case "unsupported":
                throw new NotSupportedException("Not supported here");
            default:
                throw new InvalidOperationException($"There is no step {stepId}.");
        }
    }

    public static ValueTask EndedAsync(string flowId, ConfigFlowEndReason reason) =>
        flowId == "fail" ? throw new InvalidOperationException($"Ended {flowId}: {reason}") : ValueTask.CompletedTask;

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject members => new JsonObject(members.OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => KeyValuePair.Create(member.Key, Sorted(member.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Sorted)]),
        _ => node?.DeepClone(),
    };
}
