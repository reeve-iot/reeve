using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public delegate Task<object?> FixtureFacadeAction(FacadeContext context);

public interface IFixtureFacadeActions
{
    IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; }
}

public sealed class FixtureBackground
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<Task> _tasks = [];
    private readonly Lock _lock = new();

    public CancellationToken Token => _cancellation.Token;

    public void Start(Func<CancellationToken, Task> work)
    {
        var token = _cancellation.Token;
        var task = Task.Run(() => work(token));
        lock (_lock)
        {
            _tasks.Add(task);
        }
    }

    public async Task StopAsync()
    {
        await _cancellation.CancelAsync();
        Task[] tasks;
        lock (_lock)
        {
            tasks = [.. _tasks];
            _tasks.Clear();
        }

        foreach (var task in tasks)
        {
            try
            {
                await task;
            }
            catch (Exception)
            {
            }
        }
    }
}

public static class FixtureProbe
{
    private static readonly Lock Gate = new();

    public static void Write(string path, string line)
    {
        lock (Gate)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }
}

public sealed class FacadeContext(IReadOnlyDictionary<string, string> config, IPluginHostServices host, CancellationToken cancellationToken, FixtureBackground? background = null)
{
    public void Probe(string line)
    {
        if (config.TryGetValue("probe", out var path) && path.Length > 0)
        {
            FixtureProbe.Write(path, line);
        }
    }

    public FixtureBackground Background => background ?? throw new InvalidOperationException("The fixture context has no owner for background work.");

    public IPluginHostServices Host { get; } = host;

    public IReadOnlyDictionary<string, string> Config => config;

    public CancellationToken Token { get; } = cancellationToken;

    public Guid User => Guid.Parse(config["facade-user"]);

    public bool HasUser => config.ContainsKey("facade-user");

    public Guid Device => Guid.Parse(config["facade-device"]);

    public DateTimeOffset? Observed => config.TryGetValue("facade-observed", out var value) ? DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : null;

    public string Arg => config["facade-arg"];

    public T ArgJson<T>() => JsonSerializer.Deserialize<T>(Arg, JsonSerializerOptions.Web)!;
}

public static class FixtureFacadeActions
{
    private static readonly Lazy<IReadOnlyDictionary<string, FixtureFacadeAction>> Known = new(Discover);

    public static async Task RunAsync(IReadOnlyDictionary<string, string> config, IPluginHostServices host, Action<string> probe, CancellationToken cancellationToken, FixtureBackground? background = null)
    {
        if (!config.TryGetValue("facade", out var names))
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var waiterStop = new CancellationTokenSource();
        Task? waiter = null;
        if (config.TryGetValue("facade-cancel-after", out var gate))
        {
            waiter = Task.Run(() =>
            {
                try
                {
                    FixtureGates.WaitForFile(gate, FixtureGates.Bound, waiterStop.Token);
                    cancellation.Cancel();
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        try
        {
            await RunActionsAsync(names, new FacadeContext(config, host, cancellation.Token, background), probe);
        }
        finally
        {
            await waiterStop.CancelAsync();
            if (waiter is not null)
            {
                await waiter;
            }
        }
    }

    private static async Task RunActionsAsync(string names, FacadeContext context, Action<string> probe)
    {
        foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Known.Value.TryGetValue(name, out var action))
            {
                throw new InvalidOperationException($"The fixture has no facade action {name}.");
            }

            try
            {
                var result = await action(context);
                probe("facade-result:" + JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
            }
            catch (Exception exception)
            {
                var code = exception is PluginPermissionDeniedException denied ? denied.Code : null;
                probe("facade-error:" + JsonSerializer.Serialize(new { type = exception.GetType().Name, message = exception.Message, code }, JsonSerializerOptions.Web));
            }
        }
    }

    private static IReadOnlyDictionary<string, FixtureFacadeAction> Discover() =>
        typeof(FixtureFacadeActions).Assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsClass: true } && typeof(IFixtureFacadeActions).IsAssignableFrom(type))
            .Select(type => (IFixtureFacadeActions)Activator.CreateInstance(type)!)
            .SelectMany(actions => actions.Actions)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
}

internal static class FixtureGates
{
    public static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

    public static void WaitForFile(string path, TimeSpan bound, CancellationToken cancellationToken = default)
    {
        using var signal = new ManualResetEventSlim(false);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!);
        watcher.Created += (_, _) => signal.Set();
        watcher.Changed += (_, _) => signal.Set();
        watcher.EnableRaisingEvents = true;
        var clock = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            var remaining = bound - clock.Elapsed;
            if (remaining <= TimeSpan.Zero || !signal.Wait(remaining, cancellationToken))
            {
                throw new TimeoutException($"The gate {Path.GetFileName(path)} was not released within {bound.TotalSeconds:0} seconds.");
            }

            signal.Reset();
        }
    }

    public static void Hold(ManualResetEventSlim never)
    {
        if (!never.Wait(Bound))
        {
            throw new TimeoutException($"A held fixture member was not released within {Bound.TotalSeconds:0} seconds.");
        }
    }
}
