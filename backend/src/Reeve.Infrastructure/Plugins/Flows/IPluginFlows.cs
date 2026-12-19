using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.Infrastructure.Plugins.Flows;

public enum FlowLookup
{
    Found,
    NoFlows,
    NoStartStep,
    NotRunning,
    UnknownFlow,
}

public readonly record struct FlowAnswer<T>(FlowLookup Lookup, T? Value) where T : class
{
    public static FlowAnswer<T> Found(T value) => new(FlowLookup.Found, value);

    public static FlowAnswer<T> Missing(FlowLookup lookup) => new(lookup, null);
}

public sealed record ActionEntry(string ActionId, string Label, string? RequiredClientCapability);

public interface IPluginFlows
{
    bool IsPooled(string pluginTypeId);

    Task<FlowAnswer<ConfigFlowStep>> ConfigStartAsync(
        string pluginTypeId, IPluginFactory factory, Guid subjectId, CancellationToken cancellationToken);

    Task<FlowAnswer<ConfigFlowResult>> ConfigSubmitAsync(
        IPluginFactory factory,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        ConfigFlowContext context,
        Guid subjectId,
        TimeSpan bound,
        CancellationToken cancellationToken);

    Task ConfigEndedAsync(
        string pluginTypeId,
        IPluginFactory factory,
        string flowId,
        ConfigFlowEndReason reason,
        CancellationToken cancellationToken);

    Task<FlowAnswer<ConfigFlowStep>> RepairStartAsync(
        Guid instanceId, string pluginTypeId, string repairFlowId, CancellationToken cancellationToken);

    Task<FlowAnswer<ConfigFlowResult>> RepairSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        RepairFlowContext context,
        TimeSpan bound,
        CancellationToken cancellationToken);

    IReadOnlyList<ActionEntry> Actions(Guid instanceId);

    Task<FlowAnswer<ConfigFlowStep>> ActionStartAsync(Guid instanceId, string actionId, CancellationToken cancellationToken);

    Task<FlowAnswer<ConfigFlowResult>> ActionSubmitAsync(
        string pluginTypeId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        TimeSpan bound,
        CancellationToken cancellationToken);

    Task ActionEndedAsync(
        Guid instanceId, string actionId, string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken);
}
