using System.Reflection;
using System.Text.Json;
using Reeve.PluginAbstractions;

namespace PluginForPool;

public delegate Task<object?> FixtureFacadeAction(FacadeContext context);

public interface IFixtureFacadeActions
{
    IReadOnlyDictionary<string, FixtureFacadeAction> Actions { get; }
}

public sealed class FacadeContext(IReadOnlyDictionary<string, string> config, IPluginHostServices host, CancellationToken cancellationToken)
{
    public IPluginHostServices Host { get; } = host;

    public CancellationToken Token { get; } = cancellationToken;

    public Guid User => Guid.Parse(config["facade-user"]);

    public bool HasUser => config.ContainsKey("facade-user");

    public Guid Device => Guid.Parse(config["facade-device"]);

    public string Arg => config["facade-arg"];

    public T ArgJson<T>() => JsonSerializer.Deserialize<T>(Arg, JsonSerializerOptions.Web)!;
}

public static class FixtureFacadeActions
{
    private static readonly Lazy<IReadOnlyDictionary<string, FixtureFacadeAction>> Known = new(Discover);

    public static async Task RunAsync(IReadOnlyDictionary<string, string> config, IPluginHostServices host, Action<string> probe, CancellationToken cancellationToken)
    {
        if (!config.TryGetValue("facade", out var names))
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (config.TryGetValue("facade-cancel-after", out var gate))
        {
            _ = Task.Run(() =>
            {
                FixtureGates.WaitForFile(gate);
                cancellation.Cancel();
            });
        }

        var context = new FacadeContext(config, host, cancellation.Token);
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
    public static void WaitForFile(string path)
    {
        using var signal = new ManualResetEventSlim(false);
        using var watcher = new FileSystemWatcher(Path.GetDirectoryName(path)!);
        watcher.Created += (_, _) => signal.Set();
        watcher.Changed += (_, _) => signal.Set();
        watcher.EnableRaisingEvents = true;
        while (!File.Exists(path))
        {
            signal.Wait();
            signal.Reset();
        }
    }
}
