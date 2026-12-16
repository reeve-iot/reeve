using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class PluginRegistry
{
    public static IReadOnlySet<string> BuiltInInstancelessPluginTypeIds { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SeedIds.SystemPluginTypeId };

    private readonly ConcurrentDictionary<string, RegisteredFactory> _factories;
    private readonly ConcurrentDictionary<string, InstancelessMarker> _instanceless;
    private readonly ILogger<PluginRegistry>? _logger;
    private readonly Lock _writeLock = new();
    private volatile DiscoveryMatcherIndex _matcherIndex;

    public PluginRegistry(
        IReadOnlyDictionary<string, IPluginFactory> factories,
        DiscoveryMatcherIndex matcherIndex,
        IReadOnlySet<string>? instancelessPluginTypeIds = null,
        ILogger<PluginRegistry>? logger = null,
        IReadOnlyDictionary<string, string?>? versions = null,
        IReadOnlyDictionary<string, string?>? instancelessVersions = null)
    {
        _factories = new ConcurrentDictionary<string, RegisteredFactory>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, factory) in factories)
        {
            string? version = null;
            versions?.TryGetValue(id, out version);
            _factories[id] = new RegisteredFactory(factory, version);
        }

        _instanceless = new ConcurrentDictionary<string, InstancelessMarker>(StringComparer.OrdinalIgnoreCase);
        if (instancelessPluginTypeIds is not null)
        {
            foreach (var id in instancelessPluginTypeIds)
            {
                string? version = null;
                instancelessVersions?.TryGetValue(id, out version);
                _instanceless.TryAdd(id, new InstancelessMarker(version));
            }
        }
        _matcherIndex = matcherIndex;
        _logger = logger;
    }

    public event Action<string>? Changed;

    public IReadOnlyCollection<IPluginFactory> GetAll() => _factories.Values.Select(e => e.Factory).ToArray();

    public IPluginFactory? Find(string pluginTypeId) =>
        _factories.TryGetValue(pluginTypeId, out var entry) ? entry.Factory : null;

    public RegisteredFactory? FindRegistered(string pluginTypeId) =>
        _factories.TryGetValue(pluginTypeId, out var entry) ? entry : null;

    public bool IsLoaded(string pluginTypeId) => _factories.ContainsKey(pluginTypeId);

    public bool IsLoadedFromDirectory(string pluginTypeId, string directory)
    {
        var factory = Find(pluginTypeId);
        string? location;
        try { location = factory is Pools.Pooled.PooledPluginFactory pooled ? pooled.AssemblyPath : factory?.GetType().Assembly.Location; }
        catch (NotSupportedException) { return false; }
        if (string.IsNullOrWhiteSpace(location))
            return false;
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(location).StartsWith(root,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }


    public void Register(IPluginFactory factory, string? version) =>
        Register(factory, version, []);

    public void Register(IPluginFactory factory, string? version, IReadOnlyList<DiscoveryMatcher> matchers)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(matchers);
        var id = factory.PluginTypeId;
        lock (_writeLock)
        {
            if (_factories.ContainsKey(id) && _logger is not null)
            {
                LogNativeFactoryReplaced(_logger, id);
            }

            _factories[id] = new RegisteredFactory(factory, version);
            _matcherIndex = _matcherIndex.WithMatchersOf(id, matchers);
        }

        Changed?.Invoke(id);
    }

    public bool Unregister(string pluginTypeId)
    {
        lock (_writeLock)
        {
            if (!_factories.TryRemove(pluginTypeId, out _))
            {
                return false;
            }

            _matcherIndex = _matcherIndex.WithMatchersOf(pluginTypeId, []);
        }

        Changed?.Invoke(pluginTypeId);
        return true;
    }

    public bool IsInstanceless(string pluginTypeId) =>
        BuiltInInstancelessPluginTypeIds.Contains(pluginTypeId) || _instanceless.ContainsKey(pluginTypeId);

    public bool IsInstanceless(string pluginTypeId, string? version) =>
        BuiltInInstancelessPluginTypeIds.Contains(pluginTypeId)
        || (_instanceless.TryGetValue(pluginTypeId, out var marker)
            && string.Equals(marker.Version, version, StringComparison.Ordinal));

    public void MarkInstanceless(string pluginTypeId) => _instanceless.TryAdd(pluginTypeId, new InstancelessMarker(null));

    public void MarkInstanceless(string pluginTypeId, string? version)
    {
        _instanceless[pluginTypeId] = new InstancelessMarker(version);
    }

    public void ClearInstanceless(string pluginTypeId) => _instanceless.TryRemove(pluginTypeId, out _);

    public DiscoveryMatcherIndex MatcherIndex => _matcherIndex;

    private sealed record InstancelessMarker(string? Version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Native plugin install for '{PluginTypeId}' is replacing the previously-registered factory of the same id (version update or re-install).")]
    private static partial void LogNativeFactoryReplaced(ILogger logger, string pluginTypeId);
}

public sealed record RegisteredFactory(IPluginFactory Factory, string? Version);
