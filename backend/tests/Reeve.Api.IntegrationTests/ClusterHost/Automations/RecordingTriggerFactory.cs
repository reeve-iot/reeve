using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Api.IntegrationTests.ClusterHost.Automations;

internal sealed class RecordingTriggerFactory : ITriggerPluginFactory
{
    public const string TypeId = "TestPulse";

    private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(10);
    private readonly List<RecordingTrigger> built = [];

    public string TriggerTypeId => TypeId;

    public string DisplayName => TypeId;

    public string Description => TypeId;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReadOnlyList<RecordingTrigger> Armed
    {
        get
        {
            lock (built)
                return [.. built.Where(trigger => trigger.Started)];
        }
    }

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config)
    {
        var trigger = new RecordingTrigger(Guid.Parse(config[TriggerSyncRunner.ReservedTriggerIdKey]));
        lock (built)
            built.Add(trigger);
        return trigger;
    }

    public async Task WaitUntilAsync(Func<IReadOnlyList<RecordingTrigger>, bool> condition, string because)
    {
        using var bound = new CancellationTokenSource(Promptly);
        while (!condition(Armed))
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), bound.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"Not within {Promptly.TotalSeconds:0} s: {because}.");
            }
        }
    }
}

internal sealed class RecordingTrigger(Guid triggerId) : ITriggerPlugin
{
    private volatile bool started;
    private volatile bool running;

    public Guid TriggerId { get; } = triggerId;

    public bool Started => started;

    public bool IsRunning => running;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        running = true;
        started = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        running = false;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
