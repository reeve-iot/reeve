using Reeve.Application.Abstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Application.Plugins.ConfigFlow;

public interface IConfigFlowOrchestrator
{
    Task<(string FlowId, ConfigFlowStep FirstStep)> StartAsync(Guid userId, string pluginTypeId, CancellationToken ct);

    Task<ConfigFlowSubmitResult> SubmitAsync(
        Guid userId,
        string flowId,
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        CancellationToken ct);

    Task<FlowPlacement> GetPlacementAsync(Guid userId, string flowId, CancellationToken ct);

    Task<bool> TryAdoptAsync(string flowId, ReplicaProcess? from, CancellationToken ct);

    Task AbortAsync(Guid userId, string flowId, CancellationToken ct);

    Task<ConfigFlowEndTarget?> EndExpiredAsync(string flowId, DateTimeOffset now, CancellationToken ct);

    Task<(string FlowId, ConfigFlowStep FirstStep)> StartOptionsFlowAsync(Guid userId, Guid instanceId, CancellationToken ct);

    Task<(string FlowId, ConfigFlowStep FirstStep)> StartActionFlowAsync(Guid userId, Guid instanceId, string actionId, CancellationToken ct);
}

public abstract record ConfigFlowSubmitResult
{
    private ConfigFlowSubmitResult() { }

    public sealed record NextStep(PluginAbstractions.Configuration.ConfigFlowStep Step) : ConfigFlowSubmitResult;

    public sealed record Done(
        Guid PluginInstanceId,
        IReadOnlyDictionary<string, object?>? ActionResult = null) : ConfigFlowSubmitResult;

    public sealed record Retry(string Message) : ConfigFlowSubmitResult;

    public sealed record Error(string Message) : ConfigFlowSubmitResult;

    public sealed record Poll(string StepId, int IntervalMs) : ConfigFlowSubmitResult;
}
