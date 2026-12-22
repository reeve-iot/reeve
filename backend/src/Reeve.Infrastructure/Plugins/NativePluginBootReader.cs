using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

internal static partial class NativePluginBootReader
{
    internal const string ReservedPluginTypeId = "reserved_plugin_type_id";

    public static NativePluginBoot Read(
        PluginsOptions options,
        InstalledPluginFiles installedPluginFiles,
        NativePluginCatalogue catalogue,
        PooledPluginFactories factories,
        NativeBootLedger ledger,
        ILogger logger)
    {
        var roots = InstalledPluginFiles.ExistingRoots(PluginRepositoryService.ResolveLoadRoots(options));
        if (roots.Count == 0)
        {
            logger.LogInformation("No existing plugin root. No plugins will be registered.");
            return new NativePluginBoot(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex([], logger),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                [],
                []);
        }

        var pins = installedPluginFiles.ReadInstalledPinsByTypeId();
        var inputs = CatalogueInputs(pins);
        var scan = catalogue.Scan(inputs.Versions, inputs.Installations);
        var registered = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);
        var matchers = new List<DiscoveryMatcher>();
        var instanceless = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var owners = new List<PooledPartsOwner>();
        var refusals = new List<NativePluginRefusal>(scan.Refusals);
        foreach (var entry in scan.Entries)
        {
            if (PluginReleaseManifest.IsReservedPluginTypeId(entry.PluginTypeId))
            {
                logger.LogError(
                    "Refusing plugin type '{PluginTypeId}' from '{Assembly}': it is reserved (an api/plugins route segment or the platform's own plugin type id). The type is NOT registered; rename it in the plugin and re-install it.",
                    entry.PluginTypeId, Path.GetFileName(entry.AssemblyPath));
                refusals.Add(new NativePluginRefusal(
                    entry.PluginTypeId, entry.Version, entry.DirectoryPath,
                    ReservedPluginTypeId, ReservedProblem(entry.PluginTypeId)));
                continue;
            }

            if (entry.Declared.Factory is { } descriptor)
            {
                registered[entry.PluginTypeId] = factories.Create(entry);
                ledger.RecordFactory(entry.PluginTypeId, entry.Version);
                matchers.AddRange(DiscoveryMatcher.From(entry.PluginTypeId, descriptor.DiscoveryMatchers));
            }
            else
            {
                instanceless.Add(entry.PluginTypeId);
                ledger.RecordNoFactory(entry.PluginTypeId, entry.Version);
            }

            IgnoredTriggerTypes.Warn(logger, entry);
            if (DeclaresParts(entry))
            {
                owners.Add(new PooledPartsOwner(
                    entry.PluginTypeId, entry.AssemblyPath, entry.Version, entry.RequestedFallback, entry.Declared));
            }

            LogRegisteredPluginTypeFromManifest(logger, entry.PluginTypeId, entry.Version ?? "(no version)");
        }

        foreach (var refusal in refusals)
        {
            if (refusal.PluginTypeId is not { } typeId)
            {
                continue;
            }

            ledger.RecordOccurrence(typeId, refusal.OccurrenceVersion, NativePluginRefusals.Occurrence(refusal.Code, refusal.Problem));
            if (!refusal.Audited)
            {
                installedPluginFiles.AuditLoadFireAndForget("plugin.load.rejected", typeId, new { pluginTypeId = typeId, reason = refusal.Code });
            }
        }

        return new NativePluginBoot(registered, new DiscoveryMatcherIndex(matchers, logger), instanceless, owners, refusals);
    }

    internal static NativeCatalogueInputs CatalogueInputs(IReadOnlyDictionary<string, InstalledPluginFiles.InstalledPin> pins) => new(
        pins.ToDictionary(pin => pin.Key, pin => (string?)pin.Value.Version, StringComparer.OrdinalIgnoreCase),
        pins.ToDictionary(pin => pin.Key, pin => pin.Value.InstallationId, StringComparer.OrdinalIgnoreCase));

    internal sealed record NativeCatalogueInputs(
        IReadOnlyDictionary<string, string?> Versions, IReadOnlyDictionary<string, Guid> Installations);

    private static bool DeclaresParts(NativePluginEntry entry) =>
        entry.Declared.Parts.Blocks.Count + entry.Declared.Parts.AlertSubscribers.Count > 0;

    private static string ReservedProblem(string pluginTypeId) =>
        $"The plugin type '{pluginTypeId}' is reserved and is not registered. Rename the plugin type and reinstall it.";

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered plugin type {PluginTypeId} {Version} from its manifest")]
    private static partial void LogRegisteredPluginTypeFromManifest(ILogger logger, string pluginTypeId, string version);
}
