using System.Runtime.Loader;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolFiringTriggerFactory : ITriggerPluginFactory
{
    public const string Id = "pool-fixture.firing-trigger";

    private static int serials;

    private readonly int serial = Interlocked.Increment(ref serials);

    public string TriggerTypeId => Id;

    public string DisplayName => "Firing trigger";

    public string Description => "Fires what its configuration says.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        config.GetValueOrDefault("create") == "throw"
            ? throw new InvalidOperationException("Fixture: this trigger's create throws.")
            : new PoolFiringTrigger(config, serial);
}

public sealed class ThrowingValue
{
    public string Secret => throw new ArgumentException("Fixture: the getter throws, secret-in-the-message.");
}

public sealed class PoolFiringTrigger(IReadOnlyDictionary<string, string> config, int factorySerial) : ITriggerPlugin
{
    private const string BlockPrefix = "block:";
    private const string GatePrefix = "gate:";
    private const string GateAfterClosePrefix = "gate-after-close:";

    private readonly object gate = new();
    private TriggerContext? context;
    private CancellationToken lifetime;
    private Task gated = Task.CompletedTask;

    public async Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        this.context = context;
        lifetime = cancellationToken;
        Mark("start");
        Mark($"factory:{factorySerial}");
        Mark($"config:{string.Join(",", config.Keys.Order(StringComparer.Ordinal))}");
        Mark($"owner:{context.OwnerId:N}");
        if (Setting("shared") == "true")
        {
            Mark($"shared:{PoolSharedCounter.Next()}");
        }

        if (Setting("watch-unload") == "true" && Setting("probe") is { } unloadProbe)
        {
            AssemblyLoadContext.GetLoadContext(typeof(PoolFiringTrigger).Assembly)!.Unloading += new UnloadMark(unloadProbe).Mark;
        }

        if (Setting("start") == "throw")
        {
            throw new InvalidOperationException("Fixture: this trigger's start throws.");
        }

        var fire = Setting("fire");
        if (fire == "start")
        {
            await FireAllAsync();
        }
        else if (fire is not null && fire.StartsWith(GatePrefix, StringComparison.Ordinal))
        {
            gated = Task.Run(() => FireAfterGateAsync(fire[GatePrefix.Length..], lifetime));
        }
        else if (fire is not null && fire.StartsWith(GateAfterClosePrefix, StringComparison.Ordinal))
        {
            _ = Task.Run(() => FireAfterGateAsync(fire[GateAfterClosePrefix.Length..], CancellationToken.None));
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Mark("stop");
        if (Setting("stop") is { } stop && stop.StartsWith(BlockPrefix, StringComparison.Ordinal))
        {
            FixtureGates.WaitForFile(stop[BlockPrefix.Length..], FixtureGates.Bound);
        }

        if (Setting("fire-stop") == "true")
        {
            await FireAllAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gated;
        Mark("dispose");
    }

    private string? Setting(string name) => config.GetValueOrDefault(name);

    private async Task FireAfterGateAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            FixtureGates.WaitForFile(path, FixtureGates.Bound, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            Mark("gate-cancelled");
            return;
        }

        await FireAllAsync();
    }

    private async Task FireAllAsync()
    {
        var count = int.Parse(Setting("count") ?? "1", System.Globalization.CultureInfo.InvariantCulture);
        var fires = new List<Task>(count);
        for (var index = 0; index < count; index++)
        {
            fires.Add(FireOneAsync(index));
        }

        await Task.WhenAll(fires);
    }

    private async Task FireOneAsync(int index)
    {
        try
        {
            await context!.FireAsync(KeyOf(index), PayloadOf(index), CancellationToken.None);
            Mark($"fired:{index}");
        }
        catch (Exception exception)
        {
            Mark($"fire-threw:{exception.GetType().Name}");
        }
    }

    private string? KeyOf(int index) =>
        Setting("key") is { } key ? (Setting("count") is null ? key : $"{key}-{index}") : null;

    private Dictionary<string, object?>? PayloadOf(int index) => Setting("payload") switch
    {
        "plain" => new Dictionary<string, object?>
        {
            ["zone"] = "driveway",
            ["confidence"] = 0.87,
            ["flag"] = true,
            ["nested"] = new Dictionary<string, object?> { ["depth"] = 1 },
            ["nothing"] = null,
        },
        "date" => new Dictionary<string, object?>
        {
            ["when"] = new DateTime(2026, 12, 4, 10, 0, 0, DateTimeKind.Utc),
            ["offset"] = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero),
            ["kept"] = "yes",
        },
        "uncarriable" => new Dictionary<string, object?>
        {
            ["bad"] = (Func<int>)(() => 1),
            ["kept"] = "yes",
        },
        "throwing" => new Dictionary<string, object?>
        {
            ["bad"] = new ThrowingValue(),
            ["kept"] = "yes",
        },
        "token" => new Dictionary<string, object?> { ["cancelled"] = lifetime.IsCancellationRequested },
        "indexed" => new Dictionary<string, object?> { ["index"] = index },
        "process" => new Dictionary<string, object?> { ["process"] = Environment.ProcessId },
        _ => null,
    };

    private void Mark(string line)
    {
        if (Setting("probe") is not { } probe)
        {
            return;
        }

        lock (gate)
        {
            File.AppendAllText(probe, line + "\n");
        }
    }
}

internal sealed class UnloadMark(string probe)
{
    public void Mark(AssemblyLoadContext _) => File.AppendAllText(probe, "unloading\n");
}
