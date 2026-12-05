using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public enum PluginFactoryOrigin
{
    HotWasm,

    HotNativeInstall,
}

public sealed class PluginRegistry
{
    public static IReadOnlySet<string> BuiltInInstancelessPluginTypeIds { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SeedIds.SystemPluginTypeId };

    private readonly ConcurrentDictionary<string, RegisteredFactory> _factories;
    private readonly ConcurrentDictionary<string, InstancelessMarker> _instanceless;
    private readonly ILogger<PluginRegistry>? _logger;
    private readonly CancellationToken _stopping;
    private readonly TimeSpan? _recheckDelay;
    private readonly IReadOnlyDictionary<string, string?> _bootOnlyPartVersions;
    private readonly IReadOnlyDictionary<string, System.Runtime.Loader.AssemblyLoadContext> _bootOnlyPartContexts;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _writeLock = new();
    private volatile DiscoveryMatcherIndex _matcherIndex;

    public PluginRegistry(
        IReadOnlyDictionary<string, IPluginFactory> factories,
        DiscoveryMatcherIndex matcherIndex,
        TimeProvider timeProvider,
        IReadOnlyDictionary<string, System.Runtime.Loader.AssemblyLoadContext> bootOnlyPartContexts,
        IReadOnlySet<string>? instancelessPluginTypeIds = null,
        ILogger<PluginRegistry>? logger = null,
        IReadOnlyDictionary<string, string?>? versions = null,
        IReadOnlyDictionary<string, string?>? instancelessVersions = null,
        CancellationToken stopping = default,
        TimeSpan? recheckDelay = null,
        IReadOnlyDictionary<string, string?>? bootOnlyPartVersions = null)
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
        _stopping = stopping;
        _recheckDelay = recheckDelay;
        _bootOnlyPartVersions = bootOnlyPartVersions ?? new Dictionary<string, string?>();
        _bootOnlyPartContexts = bootOnlyPartContexts;
        _timeProvider = timeProvider;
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


    public bool TryRegister(IPluginFactory factory, PluginFactoryOrigin origin, string? version) =>
        TryRegister(factory, origin, version, []);

    public bool TryRegister(
        IPluginFactory factory, PluginFactoryOrigin origin, string? version, IReadOnlyList<DiscoveryMatcher> matchers)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(matchers);
        var id = factory.PluginTypeId;
        RegisteredFactory? incumbent;
        lock (_writeLock)
        {
            if (_factories.TryGetValue(id, out incumbent) && !MayReplaceIncumbent(incumbent.Factory, origin, id))
            {
                return false;
            }

            _factories[id] = new RegisteredFactory(factory, version);
            _matcherIndex = _matcherIndex.WithMatchersOf(id, matchers);
        }

        if (incumbent is not null)
        {
            WatchUnload(id, incumbent);
        }

        Changed?.Invoke(id);
        return true;
    }

    private bool MayReplaceIncumbent(IPluginFactory incumbent, PluginFactoryOrigin origin, string id)
    {
        switch (origin)
        {
            case PluginFactoryOrigin.HotWasm:
                if (incumbent is WasmPluginFactoryProxy)
                {
                    return true;
                }

                _logger?.LogWarning(
                    "Refusing to register plugin factory '{PluginTypeId}': a non-WASM (native/built-in) factory with that id is already registered; not shadowing it.",
                    id);
                return false;

            case PluginFactoryOrigin.HotNativeInstall:
                if (incumbent is WasmPluginFactoryProxy)
                {
                    _logger?.LogWarning(
                        "Native plugin install for '{PluginTypeId}' is replacing a WASM registration of the same id. " +
                        "Boot resolves this collision the same way (installed native manifests seed the registry before the WASM activator runs), " +
                        "so refusing here would only leave the registry disagreeing with the database until the next restart.",
                        id);
                }
                else
                {
                    _logger?.LogInformation(
                        "Native plugin install for '{PluginTypeId}' is replacing the previously-registered factory of the same id (version update or re-install).",
                        id);
                }

                return true;

            default:
                _logger?.LogWarning(
                    "Refusing to register plugin factory '{PluginTypeId}': unrecognized registration origin {Origin} has no replacement rule.",
                    id, origin);
                return false;
        }
    }

    public bool Unregister(string pluginTypeId)
    {
        RegisteredFactory? removed;
        lock (_writeLock)
        {
            if (!_factories.TryRemove(pluginTypeId, out removed))
            {
                return false;
            }

            _matcherIndex = _matcherIndex.WithMatchersOf(pluginTypeId, []);
        }

        WatchUnload(pluginTypeId, removed);
        Changed?.Invoke(pluginTypeId);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WatchUnload(string pluginTypeId, RegisteredFactory released)
    {
        var assembly = released.Factory.GetType().Assembly;
        if (_logger is not null && AssemblyLoadContext.GetLoadContext(assembly) is PluginLoadContext)
        {
            var keptByDesign = IsSameBootContext(pluginTypeId, assembly, _bootOnlyPartContexts);
            _bootOnlyPartVersions.TryGetValue(pluginTypeId, out var bootOnlyVersion);
            var schedule = _recheckDelay is { } delay
                ? new[] { delay, delay * 2, delay * 3 }
                : null;
            UnloadRecheck.Schedule(new WeakReference(assembly), $"factory of type '{pluginTypeId}'", _logger, _stopping,
                timeProvider: _timeProvider,
                keptByDesign: keptByDesign,
                keptReason: keptByDesign ? $"boot-only registrations from version {bootOnlyVersion} remain until restart" : null,
                version: released.Version ?? "unknown", pluginType: pluginTypeId, kind: "factory", schedule: schedule);
        }
    }

    internal static bool IsSameBootContext(string pluginTypeId, Assembly assembly,
        IReadOnlyDictionary<string, System.Runtime.Loader.AssemblyLoadContext> bootContexts) =>
        bootContexts.TryGetValue(pluginTypeId, out var bootContext)
        && ReferenceEquals(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly), bootContext);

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
}

public sealed record RegisteredFactory(IPluginFactory Factory, string? Version);
