using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.Repairs;

namespace PluginForPool;

public sealed partial class PoolFixtureFactory : IConfigFlowFactory, IRepairFlowFactory
{
    private readonly FixtureFlowLog _flowLog = new();
    private readonly Lazy<IReadOnlyCollection<IRepairFlow>> _repairFlows;

    public PoolFixtureFactory()
    {
        _repairFlows = new Lazy<IReadOnlyCollection<IRepairFlow>>(() => [new FixtureRepairFlow(_flowLog)]);
    }

    private const string StartStepId = "start";

    public ConfigFlowStep? StartStep => ConfigFlowStep.Form(StartStepId, "Start", [new PluginConfigField("host", "Host", PluginConfigFieldType.Text, true, false, null, null)], "Describe");

    public IReadOnlyCollection<IRepairFlow> RepairFlows => _repairFlows.Value;

    public async Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
    {
        if (stepId == StartStepId)
        {
            return new ConfigFlowResult.Finish(new Dictionary<string, object?>(answers));
        }

        return await FixtureFlowSteps.RunAsync(
            stepId,
            answers,
            context.PriorStepAnswers,
            context.HostServices,
            _flowLog,
            $"{context.FlowId}|{context.PluginTypeId}|{context.UserId}|{context.PendingPluginInstanceId}",
            context.OAuth,
            ct)
        ?? new ConfigFlowResult.Error($"The fixture has no step {stepId}.");
    }

    public ValueTask OnFlowEndedAsync(string flowId, ConfigFlowEndReason reason, CancellationToken cancellationToken)
    {
        _flowLog.Add($"{flowId}:{reason}");
        return ValueTask.CompletedTask;
    }
}
