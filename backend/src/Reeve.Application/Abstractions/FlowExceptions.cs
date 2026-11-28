namespace Reeve.Application.Abstractions;

public sealed class FlowOwnerLostException(string flowId)
    : Exception($"Flow '{flowId}' is no longer owned by this process.")
{
    public string FlowId { get; } = flowId;
}
