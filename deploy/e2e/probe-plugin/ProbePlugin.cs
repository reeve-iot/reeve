using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.E2e.Probe;

public sealed class ProbeRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ProbeFactory()];
}

public sealed class ProbeFactory : IPluginFactory
{
    public string PluginTypeId => "e2e.probe";
    public string DisplayName => "Placement probe";
    public string Description => "Runs an action step on the instance and holds it until a second action releases it.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
    public IReadOnlyList<string> RequestedPermissions => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new ProbePlugin(instanceId);
}

internal sealed class ProbePlugin : IReevePlugin, IInstanceActionFlowProvider
{
    private readonly SemaphoreSlim released = new(0);

    public ProbePlugin(Guid instanceId) =>
        InstanceActionFlows =
        [
            new ProbeAction("probe", async cancellationToken =>
            {
                await released.WaitAsync(cancellationToken);
                return Ran(instanceId);
            }),
            new ProbeAction("release", _ =>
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

internal sealed class ProbeAction(string actionId, Func<CancellationToken, Task<ConfigFlowResult>> run) : IInstanceActionFlow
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
