using Reeve.Contracts;

namespace Reeve.Mobile.Core.Services.ActionFlows;

public interface IActionFlowApiClient
{
    Task<IReadOnlyList<PluginInstanceResponse>> GetInstancesAsync(CancellationToken ct = default);

    Task<ConfigFlowStartResponse> StartAsync(Guid instanceId, string actionId, CancellationToken ct = default);

    Task<ConfigFlowSubmitResponse> SubmitAsync(
        string flowId, string stepId, IReadOnlyDictionary<string, object?> answers, CancellationToken ct = default);

    Task AbortAsync(string flowId, CancellationToken ct = default);
}
