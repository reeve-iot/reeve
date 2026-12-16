using Reeve.PluginAbstractions;

namespace Reeve.Roll.Echo;

public sealed class RollEchoRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new RollEchoFactory()];
}

public sealed class RollEchoFactory : IPluginFactory
{
#if ROLL_ECHO_3
    public const string TypeId = "roll.echo-3";
#elif ROLL_ECHO_2
    public const string TypeId = "roll.echo-2";
#else
    public const string TypeId = "roll.echo-1";
#endif

    public string PluginTypeId => TypeId;
    public string DisplayName => "Roll harness workload";
    public string Description => "Declares one workload, so the harness has a deployment-bearing plugin to update.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];
    public IReadOnlyList<string> RequestedPermissions => [PluginPermissions.WorkloadsDeploy];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new RollEchoPlugin();
}

internal sealed class RollEchoPlugin : IReevePlugin
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
