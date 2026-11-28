namespace Reeve.Application.Plugins.ConfigFlow;

public sealed record ConfigFlowEndTarget(
    string FlowId,
    Guid UserId,
    string PluginTypeId,
    bool IsActionFlow,
    Guid? ActionInstanceId,
    string? ActionId)
{
    public static ConfigFlowEndTarget From(ConfigFlowState state) =>
        new(state.FlowId, state.UserId, state.PluginTypeId, state.IsActionFlow, state.ActionFlowInstanceId, state.ActionId);
}
