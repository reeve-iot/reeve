using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Tests.Shared.Fakes;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

internal sealed class ConfigFlowDialogs
{
    public InMemoryDialogs Cluster { get; } = new();

    public int OpenFlows => Cluster.Open;

    public bool HasFlow(string flowId) => Cluster.StateOf(flowId) is not null;

    public ConfigFlowState Peek(string flowId) => ConfigFlowOrchestrator.Read(Cluster.StateOf(flowId)!);

    public void Replace(ConfigFlowState state) => Cluster.Replace(state.FlowId, ConfigFlowOrchestrator.Write(state));
}
