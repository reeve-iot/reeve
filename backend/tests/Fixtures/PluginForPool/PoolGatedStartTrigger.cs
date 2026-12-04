using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolGatedStartTriggerFactory : ITriggerPluginFactory
{
    public const string Id = "pool-fixture.gated-start-trigger";

    public string TriggerTypeId => Id;

    public string DisplayName => "Gated start trigger";

    public string Description => "Starts when its gate file appears, whatever its token says.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) => new PoolGatedStartTrigger(config);
}

public sealed class PoolGatedStartTrigger(IReadOnlyDictionary<string, string> config) : ITriggerPlugin
{
    private readonly object gate = new();

    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        Mark("entered");
        if (config.TryGetValue("cancelled", out var cancelledProbe))
        {
            cancellationToken.Register(() => File.AppendAllText(cancelledProbe, "cancelled\n"));
        }

        await Task.Run(() => FixtureGates.WaitForFile(config["gate"], FixtureGates.Bound), CancellationToken.None);
        Mark("started");
        if (config.GetValueOrDefault("fire") == "true")
        {
            try
            {
                await context.FireAsync(null, null, CancellationToken.None);
                Mark("fired");
            }
            catch (Exception exception)
            {
                Mark($"fire-threw:{exception.GetType().Name}");
            }
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Mark("stop");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Mark("dispose");
        return ValueTask.CompletedTask;
    }

    private void Mark(string line)
    {
        lock (gate)
        {
            File.AppendAllText(config["probe"], line + "\n");
        }
    }
}
