using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Discovery;
using ReeveWorkflow.Abstractions;

namespace PluginWithEveryDeclaredPart;

public sealed class EveryDeclaredPartRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new EveryDeclaredPartFactory()];
}

public sealed class EveryDeclaredPartTriggerRegistration : ITriggerPluginRegistration
{
    public IReadOnlyCollection<ITriggerPluginFactory> GetTriggerPluginFactories() => [new EveryDeclaredPartTriggerFactory()];
}

public sealed class EveryDeclaredPartBlockRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new EveryDeclaredPartBlockFactory()];
}

public sealed class EveryDeclaredPartAlertSubscriber : ISystemAlertSubscriber
{
    public Task OnAlertRaisedAsync(RepairsIssueRaisedEvent alert, CancellationToken ct) => Task.CompletedTask;
}

public sealed class EveryDeclaredPartFactory : IPluginFactory, IConfigFlowFactory
{
    public string PluginTypeId => "every-declared-part";
    public string DisplayName => "Every Declared Part";
    public string Description => "Declares every part the declared section can hold.";
    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new("mode", "Mode", PluginConfigFieldType.Select, true, false, "fast", "How it runs.")
        {
            Options = [new PluginConfigFieldOption("fast", "Fast"), new PluginConfigFieldOption("slow", "Slow")],
        },
        new("token", "Token", PluginConfigFieldType.Password, true, true, "unset", "A secret value."),
        new("port", "Port", PluginConfigFieldType.Integer, false, false, "8080", "Where it listens."),
        new("enabled", "Enabled", PluginConfigFieldType.Boolean, false, false, "true", "Whether it runs."),
        new("notes", "Notes", PluginConfigFieldType.LargeText, false, false, "none", "Free text."),
        new("bare", "Bare", PluginConfigFieldType.Text, false, false, null, null),
    ];

    public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
    [
        new PluginDiscoveryMatcher(
            "mdns",
            new Dictionary<string, string> { ["service"] = "_every._tcp" },
            new Dictionary<string, string> { ["host"] = "every.local" }),
        new PluginDiscoveryMatcher(null, new Dictionary<string, string> { ["service"] = "_bare._tcp" }),
    ];

    public IReadOnlyList<string> RequestedPermissions => ["devices.read", "http.outbound"];
    public IReadOnlyList<string> RequestedDeviceTypes => ["Switch"];
    public IReadOnlyList<string> RequestedHosts => ["example.org"];

    public ConfigFlowStep? StartStep => ConfigFlowStep.Form("start", "Start", [], "Describe");

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct) =>
        Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Fixture only."));

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
        => throw new NotSupportedException("Fixture only.");
}

public sealed class EveryDeclaredPartTriggerFactory : ITriggerPluginFactory
{
    public string TriggerTypeId => "every-declared-part.trigger";
    public string DisplayName => "Every Declared Part Trigger";
    public string Description => "A trigger with a configuration and a payload.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new("level", "Level", PluginConfigFieldType.Select, true, false, "a", "Which level.")
        {
            Options = [new PluginConfigFieldOption("a", "Alpha"), new PluginConfigFieldOption("b", "Beta")],
        },
    ];

    public IReadOnlyCollection<TriggerPayloadField> FirePayloadSchema =>
    [
        new("deviceId", "String", "The device that fired."),
        new("level", "Number", "How strong it was."),
    ];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => throw new NotSupportedException("Fixture only.");
}

public sealed class EveryDeclaredPartBlockFactory : IWorkflowBlockFactory
{
    public string BlockTypeId => "every-declared-part.block";
    public string DisplayName => "Every Declared Part Block";
    public string Description => "A block that sets every member of its description.";
    public string Category => "Fixture";

    public IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Items", "Items", PortValueType.OfDeclaration("Collection<$T>"), true),
        new("Mode", "Mode", PortValueType.String, true, ["One", "Two"])
        {
            ScopeVariables = [new ExpressionScopeVariable("item", "$T")],
            SecretValues = true,
        },
    ];

    public IReadOnlyCollection<BlockPortDefinition> Outputs =>
        [new("Result", "Result", PortValueType.OfDeclaration("$T"), true)];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new("Text", "Text", ConfigFieldType.String, Required: true, DefaultValue: "abc", Description: "A string."),
        new("Ratio", "Ratio", ConfigFieldType.Number, Required: true, DefaultValue: "1.5", Description: "A number."),
        new("Flag", "Flag", ConfigFieldType.Boolean, Required: true, DefaultValue: "true", Description: "A flag."),
        new("Limit", "Limit", ConfigFieldType.Int, Required: true, DefaultValue: "3", Description: "A count."),
        new("Script", "Script", ConfigFieldType.Code, Required: true, DefaultValue: "x", Description: "Code."),
        new("Kind", "Kind", ConfigFieldType.Enum, Required: true, DefaultValue: "red", Description: "A choice.")
        {
            AllowedValues = ["red", "green"],
        },
        new("Bare", "Bare", ConfigFieldType.String, Required: false),
    ];

    public bool IsIdempotent => true;
    public bool IsPrivileged => true;
    public string? Source => "every-declared-part-source";
    public bool HasDynamicPorts => true;
    public bool SupportsDeclaredOutputs => true;
    public bool DeclaredOutputsCollect => true;
    public IReadOnlyList<WorkflowTypeParameter> TypeParameters => [new("T", ["Comparable"])];
    public IReadOnlyCollection<string> SubCanvasNames => ["Body"];
    public bool OnlyDrivesItsSubCanvases => true;
    public bool CanSuspend => true;
    public bool PortsAreResolvedElsewhere => true;
    public string? RunsWorkflowFrom => "Workflow";

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) =>
        [new("Entry", "Entry", PortValueType.OfDeclaration("$T"), true)];

    public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) =>
        [new("Exit", "Exit", PortValueType.Boolean, true)];

    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Fixture only.");
}
