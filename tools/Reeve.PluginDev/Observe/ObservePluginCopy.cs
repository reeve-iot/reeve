using System.Reflection;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;

namespace Reeve.PluginDev.Observe;

internal sealed class ObservePluginException(string message) : Exception(message);

internal sealed class ObservePluginCopy : IAsyncDisposable
{
    private readonly PoolPluginLoadContext _context;

    private ObservePluginCopy(PoolPluginLoadContext context, ObserveHostServices host, IReevePlugin plugin,
        string pluginTypeId, string? pluginVersion)
    {
        _context = context;
        Host = host;
        Plugin = plugin;
        PluginTypeId = pluginTypeId;
        PluginVersion = pluginVersion;
        Ingestor = plugin as IAdapterDataFrameIngestor
            ?? throw new ObservePluginException(
                $"{pluginTypeId} does not implement {nameof(IAdapterDataFrameIngestor)}, so there is no ingestor to replay frames through.");
        Consumer = plugin as IAdapterObservationConsumer
            ?? throw new ObservePluginException(
                $"{pluginTypeId} does not implement {nameof(IAdapterObservationConsumer)}, so no replica of it observes anything.");
        Checkpoints = plugin as IAdapterObservationCheckpointSource;
    }

    public ObserveHostServices Host { get; }
    public IReevePlugin Plugin { get; }
    public string PluginTypeId { get; }
    public string? PluginVersion { get; }
    public IAdapterDataFrameIngestor Ingestor { get; }
    public IAdapterObservationConsumer Consumer { get; }
    public IAdapterObservationCheckpointSource? Checkpoints { get; }

    public static ObservePluginCopy Load(string dllPath, string replicaId, Guid instanceId, ILogger logger, bool follower)
    {
        var context = new PoolPluginLoadContext(dllPath, $"observe-{replicaId}");
        var assembly = context.LoadFromAssemblyPath(dllPath);
        var factoryType = Array.Find(Types(assembly), t =>
            t is { IsClass: true, IsAbstract: false } && typeof(IPluginFactory).IsAssignableFrom(t))
            ?? throw new ObservePluginException($"{Path.GetFileName(dllPath)} contains no {nameof(IPluginFactory)}.");
        var factory = (IPluginFactory)(Activator.CreateInstance(factoryType)
            ?? throw new ObservePluginException($"{factoryType.FullName} could not be constructed."));
        var host = new ObserveHostServices(replicaId, owns: !follower, logger, new ObserveEffects(refuse: follower));
        var plugin = factory.Create(instanceId, new Dictionary<string, string>(StringComparer.Ordinal), host);
        var version = assembly.GetName().Version?.ToString();
        return new ObservePluginCopy(context, host, plugin, factory.PluginTypeId, version);
    }

    public async ValueTask DisposeAsync()
    {
        await Plugin.DisposeAsync();
        Host.Dispose();
        _context.Retire();
    }

    private static Type[] Types(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return [.. ex.Types.OfType<Type>()];
        }
    }
}
