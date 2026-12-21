using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Roll.Probe;

public sealed class RollProbeRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new RollProbeFactory()];
}

public sealed class RollProbeFactory : IPluginFactory
{
    public string PluginTypeId => "roll.probe";
    public string DisplayName => "Roll harness placement probe";
    public string Description => "Runs an action step on the instance and holds it until a second action releases it.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
    public IReadOnlyList<string> RequestedPermissions => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new RollProbePlugin(instanceId);
}

internal sealed class RollProbePlugin : IReevePlugin, IInstanceActionFlowProvider
{
    private readonly SemaphoreSlim released = new(0);

    public RollProbePlugin(Guid instanceId) =>
        InstanceActionFlows =
        [
            new RollProbeAction("probe", async cancellationToken =>
            {
                await released.WaitAsync(cancellationToken);
                return Ran(instanceId);
            }),
            new RollProbeAction("release", _ =>
            {
                released.Release();
                return Task.FromResult(Ran(instanceId));
            }),
        ];

    public IReadOnlyCollection<IInstanceActionFlow> InstanceActionFlows { get; }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static ConfigFlowResult Ran(Guid instanceId) => new ConfigFlowResult.Finish(new Dictionary<string, object?>
    {
        ["instanceId"] = instanceId.ToString(),
        ["machine"] = Environment.MachineName,
    });
}

internal sealed class RollProbeAction(string actionId, Func<CancellationToken, Task<ConfigFlowResult>> run) : IInstanceActionFlow
{
    public string ActionId => actionId;

    public string Label => actionId;

    public ConfigFlowStep StartStep => ConfigFlowStep.InfoMessage(actionId, actionId);

    public Task<ConfigFlowResult> SubmitAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        InstanceActionContext context,
        CancellationToken cancellationToken) => run(cancellationToken);
}
