using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public interface IWasmRegistryReconciler
{
    Task<int> ReconcileMissingAsync(CancellationToken ct);

    bool Evict(string pluginTypeId);

    bool IsRegistered(string pluginTypeId);

    bool IsRegisteredFromDirectory(string pluginTypeId, string directory);
}

internal sealed class WasmBootRegistrationActivator(
    IWasmRegistrar registrar,
    PluginRegistry pluginRegistry,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<WasmBootRegistrationActivator> logger,
    IServiceScopeFactory scopeFactory,
    PluginRuntimeRecords runtimeRecords) : IWasmRegistryReconciler
{
    private readonly PluginsOptions _options = pluginsOptions.Value;

    public async Task<WasmBootScan> ActivateAsync(CancellationToken ct)
    {
        var scan = new WasmBootScan();
        await ScanAndRegisterAsync(onlyMissing: false, only: null, scan, ct).ConfigureAwait(false);
        return scan;
    }

    public async Task<int> ReconcileMissingAsync(CancellationToken ct) =>
        await ScanAndRegisterAsync(onlyMissing: true, only: null, scan: null, ct).ConfigureAwait(false);

    public async Task<int> RegisterAfterRestoreAsync(WasmBootScan scan, CancellationToken ct)
    {
        try
        {
            return await ScanAndRegisterAsync(
                onlyMissing: true,
                id => scan.UnmetPins.ContainsKey(id) || !scan.SeenTypeIds.Contains(id),
                scan: null,
                ct).ConfigureAwait(false);
        }
        catch (PluginRecordsUnreadableException ex)
        {
            logger.LogWarning(ex, "WASM registration after the artifact restore: could not read the install records; nothing is registered from a guess.");
            foreach (var (pluginTypeId, pin) in scan.UnmetPins)
            {
                if (IsRegistered(pluginTypeId))
                    continue;
                Record(pluginTypeId, $"the pinned version {pin} is not on disk");
                logger.LogError(
                    ex,
                    "WASM boot registration: '{PluginTypeId}' is NOT loaded; the install record pinned {Pinned}, which was not on disk, and the records could not be read again after the restore.",
                    pluginTypeId, pin);
            }

            return 0;
        }
    }

    private async Task<int> ScanAndRegisterAsync(
        bool onlyMissing, Func<string, bool>? only, WasmBootScan? scan, CancellationToken ct)
    {
        var roots = PluginRepositoryService.ResolveLoadRoots(_options)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.Ordinal)
            .Where(Directory.Exists)
            .ToList();

        if (roots.Count == 0)
            return 0;

        var wasmManifests = new List<InstalledPluginManifest>();
        foreach (var root in roots)
        {
            foreach (var manifest in InstalledPluginManifest.ScanInstallRoot(
                root,
                invalidManifestPath => logger.LogWarning(
                    "WASM boot registration: ignoring malformed plugin manifest at '{Path}'.",
                    invalidManifestPath)))
            {
                if (manifest.LoaderKind != PluginLoaderKind.Wasm)
                    continue;
                wasmManifests.Add(manifest);
            }
        }

        var registered = 0;

        var manifestsByTypeId = new Dictionary<string, List<InstalledPluginManifest>>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in wasmManifests)
        {
            if (!manifestsByTypeId.TryGetValue(manifest.PluginTypeId, out var list))
                manifestsByTypeId[manifest.PluginTypeId] = list = [];
            list.Add(manifest);
        }

        scan?.SeenTypeIds.UnionWith(manifestsByTypeId.Keys);
        var pluginTypeIds = onlyMissing
            ? manifestsByTypeId.Keys.Where(id => !IsRegistered(id) && (only is null || only(id))).ToList()
            : manifestsByTypeId.Keys.ToList();
        if (pluginTypeIds.Count == 0)
            return 0;

        Dictionary<string, string> pins;
        Dictionary<string, Guid> installations;
        try
        {
            (pins, installations) = ReadPins();
        }
        catch (Exception ex) when (onlyMissing && only is null && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            logger.LogWarning(ex, "WASM reconcile: could not read the install records; nothing is registered from a guess.");
            return 0;
        }

        var refusalRoot = UnrecordedPluginTypes.RefusalRoot(_options);
        foreach (var pluginTypeId in pluginTypeIds)
        {
            var pin = pins.TryGetValue(pluginTypeId, out var pinned) && !string.IsNullOrWhiteSpace(pinned) ? pinned : null;
            var candidates = manifestsByTypeId[pluginTypeId];

            if (refusalRoot is not null && pin is null)
            {
                candidates = candidates.Where(c => !UnrecordedPluginTypes.IsUnder(refusalRoot, c)).ToList();
                if (candidates.Count == 0)
                {
                    Record(pluginTypeId, "no install record; not registered");
                    continue;
                }
            }

            var manifest = PluginLoader.PickInstalledManifest(candidates, pin, installations.TryGetValue(pluginTypeId, out var installationId) ? installationId : null);
            if (manifest is null && scan is not null)
            {
                scan.UnmetPins[pluginTypeId] = pin!;
                logger.LogInformation(
                    "WASM boot registration: '{PluginTypeId}' waits for the artifact restore; the install record pins {Pinned}, which is not on disk yet.",
                    pluginTypeId, pin);
                continue;
            }

            if (manifest is null)
            {
                Record(pluginTypeId, $"the pinned version {pin} is not on disk");
                logger.LogError(
                    "WASM boot registration: '{PluginTypeId}' is NOT loaded; the install record pins {Pinned}, which is not on disk.",
                    pluginTypeId, pin);
                continue;
            }

            WasmRegisterOutcome outcome;
            try
            {
                outcome = await registrar.RegisterOrReplaceAsync(manifest, pin, ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                Record(pluginTypeId, $"registration threw: {ex.Message}");
                logger.LogError(ex, "WASM boot registration: registering '{PluginTypeId}' threw; continuing.", pluginTypeId);
                continue;
            }

            if (outcome.Registered)
            {
                registered++;
                if (pluginRegistry.Find(pluginTypeId) is { } factory)
                    await PluginSensitiveConfigMigrationPass.RunFactoryBestEffortAsync(
                        factory, scopeFactory, logger, ct).ConfigureAwait(false);
                if (onlyMissing)
                    logger.LogInformation(
                        "WASM reconcile: self-healed missing plugin type '{PluginTypeId}' (kind {Kind}) from '{Directory}'.",
                        manifest.PluginTypeId, outcome.Kind, manifest.DirectoryPath);
            }
            else
                logger.LogWarning(
                    "WASM boot registration: declined plugin '{PluginTypeId}' ({Reason}).",
                    manifest.PluginTypeId, outcome.DeclineReason);
        }

        if (onlyMissing)
            logger.LogInformation("WASM reconcile: self-healed {Count} missing WASM plugin type(s).", registered);
        else
            logger.LogInformation("WASM boot registration: registered {Count} WASM plugin type(s).", registered);
        return registered;
    }

    private (Dictionary<string, string> Pins, Dictionary<string, Guid> Installations) ReadPins()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return (PluginLoader.LoadInstalledVersionsByTypeId(db), PluginLoader.LoadInstallationIdsByTypeId(db));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new PluginRecordsUnreadableException(ex);
        }
    }

    private void Record(string pluginTypeId, string reason) =>
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Registration(pluginTypeId), null, reason);

    public bool IsRegistered(string pluginTypeId) =>
        pluginRegistry.IsLoaded(pluginTypeId) || pluginRegistry.IsInstanceless(pluginTypeId);

    public bool IsRegisteredFromDirectory(string pluginTypeId, string directory) =>
        registrar.IsRegisteredFromDirectory(pluginTypeId, directory);

    public bool Evict(string pluginTypeId) => registrar.EvictType(pluginTypeId);
}

internal sealed class WasmBootScan
{
    public Dictionary<string, string> UnmetPins { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> SeenTypeIds { get; } = new(StringComparer.OrdinalIgnoreCase);
}
