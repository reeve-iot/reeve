using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Versioning;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Alerts;
using Reeve.PluginAbstractions.Discovery;
using AppAuditEntry = Reeve.Application.Auditing.AuditEntry;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins;

public sealed class PluginLoader(
    ILogger<PluginLoader> logger,
    IServiceScopeFactory scopeFactory,
    IOptions<PluginsOptions> pluginsOptions,
    IOptions<PluginOAuthOptions> pluginOAuthOptions,
    IWorkflowTypeRegistry typeRegistry,
    IHostRuntimeVersion hostRuntime,
    ITrustedKeysSource trustedKeysSource,
    IPooledPluginTypes? pooledTypes = null)
{
    private volatile IReadOnlyList<PooledPartsOwner> _pooledPartsOwners = [];

    internal IReadOnlyList<PooledPartsOwner> PooledPartsOwners => _pooledPartsOwners;

    private readonly PluginsOptions _options = pluginsOptions.Value;
    private readonly PluginOAuthOptions _oauthOptions = pluginOAuthOptions.Value;

    internal (IReadOnlyDictionary<string, IPluginFactory> Factories,
            DiscoveryMatcherIndex MatcherIndex,
            IReadOnlyList<IWorkflowBlockRegistration> WorkflowBlockRegistrations,
            IReadOnlyList<PluginAlertSubscriberType> SystemAlertSubscriberTypes,
            IReadOnlyList<ITriggerPluginRegistration> TriggerPluginRegistrations,
            IReadOnlySet<string> InstancelessPluginTypeIds) Load(string pluginDirectory)
        => Load(new[] { pluginDirectory });

    internal (IReadOnlyDictionary<string, IPluginFactory> Factories,
            DiscoveryMatcherIndex MatcherIndex,
            IReadOnlyList<IWorkflowBlockRegistration> WorkflowBlockRegistrations,
            IReadOnlyList<PluginAlertSubscriberType> SystemAlertSubscriberTypes,
            IReadOnlyList<ITriggerPluginRegistration> TriggerPluginRegistrations,
            IReadOnlySet<string> InstancelessPluginTypeIds) Load(IReadOnlyList<string> pluginRoots, NativeBootLedger? ledger = null)
    {
        var roots = ExistingRoots(pluginRoots);
        if (roots.Count == 0)
            return Load(pluginRoots, ledger, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        var signingInfoByEntryPath = new Dictionary<string, DllSigningInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            foreach (var entry in LoadSigningInfo(root))
                signingInfoByEntryPath.TryAdd(entry.Key, entry.Value);

        return Load(pluginRoots, ledger, ReadInstalledVersionsByTypeId(), signingInfoByEntryPath);
    }

    internal (IReadOnlyDictionary<string, IPluginFactory> Factories,
            DiscoveryMatcherIndex MatcherIndex,
            IReadOnlyList<IWorkflowBlockRegistration> WorkflowBlockRegistrations,
            IReadOnlyList<PluginAlertSubscriberType> SystemAlertSubscriberTypes,
            IReadOnlyList<ITriggerPluginRegistration> TriggerPluginRegistrations,
            IReadOnlySet<string> InstancelessPluginTypeIds) Load(
        IReadOnlyList<string> pluginRoots, NativeBootLedger? ledger, Dictionary<string, string> installedVersionByTypeId)
        => Load(pluginRoots, ledger, installedVersionByTypeId, null);

    private (IReadOnlyDictionary<string, IPluginFactory> Factories,
            DiscoveryMatcherIndex MatcherIndex,
            IReadOnlyList<IWorkflowBlockRegistration> WorkflowBlockRegistrations,
            IReadOnlyList<PluginAlertSubscriberType> SystemAlertSubscriberTypes,
            IReadOnlyList<ITriggerPluginRegistration> TriggerPluginRegistrations,
            IReadOnlySet<string> InstancelessPluginTypeIds) Load(
        IReadOnlyList<string> pluginRoots,
        NativeBootLedger? ledger,
        Dictionary<string, string> installedVersionByTypeId,
        IReadOnlyDictionary<string, DllSigningInfo>? preloadedSigningInfoByEntryPath)
    {
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase);
        var allMatchers = new List<DiscoveryMatcher>();
        var workflowBlockRegistrations = new List<IWorkflowBlockRegistration>();
        var systemAlertSubscriberTypes = new List<PluginAlertSubscriberType>();
        var triggerPluginRegistrations = new List<ITriggerPluginRegistration>();
        var registrationOwnerTypeIds = new List<string>();
        var pooledPartsOwners = new Dictionary<string, PooledPartsOwner>(StringComparer.OrdinalIgnoreCase);
        _pooledPartsOwners = [];

        var roots = ExistingRoots(pluginRoots);

        if (roots.Count == 0)
        {
            logger.LogInformation(
                "No existing plugin root among [{Roots}]. No plugins will be loaded.",
                string.Join(", ", pluginRoots));
            return (factories, new DiscoveryMatcherIndex(allMatchers),
                workflowBlockRegistrations, systemAlertSubscriberTypes, triggerPluginRegistrations,
                (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var manifestsByRoot = roots.ToDictionary(root => root, root => InstalledPluginManifest.ScanInstallRoot(
            root,
            invalidManifestPath => logger.LogWarning(
                "Ignoring malformed plugin manifest at '{Path}'; falling back to the naming convention for that directory.",
                invalidManifestPath)), StringComparer.Ordinal);
        var entryResolutions = new Dictionary<string, Reeve.Application.Versioning.PluginEntryResolution>(StringComparer.Ordinal);
        foreach (var manifest in manifestsByRoot.Values.SelectMany(manifests => manifests))
            entryResolutions[Path.GetFullPath(manifest.DirectoryPath)] = manifest.ResolveEntry(hostRuntime);

        var signingInfoByEntryPath = preloadedSigningInfoByEntryPath is null
            ? new Dictionary<string, DllSigningInfo>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DllSigningInfo>(preloadedSigningInfoByEntryPath, StringComparer.OrdinalIgnoreCase);
        if (preloadedSigningInfoByEntryPath is null)
            foreach (var root in roots)
                foreach (var kv in LoadSigningInfo(root, entryResolutions))
                    signingInfoByEntryPath.TryAdd(kv.Key, kv.Value);

        var candidatesByTypeId = new Dictionary<string, List<InstalledPluginManifest>>(StringComparer.OrdinalIgnoreCase);
        var manifestDirectories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            foreach (var m in manifestsByRoot[root])
            {
                manifestDirectories.Add(Path.GetFullPath(m.DirectoryPath));

                if (!candidatesByTypeId.TryGetValue(m.PluginTypeId, out var list))
                {
                    list = new List<InstalledPluginManifest>();
                    candidatesByTypeId[m.PluginTypeId] = list;
                }
                list.Add(m);
            }
        }

        var refusalRoot = UnrecordedPluginTypes.RefusalRoot(_options);
        var installManifests = new List<InstalledPluginManifest>();
        foreach (var (pluginTypeId, allCandidates) in candidatesByTypeId)
        {
            installedVersionByTypeId.TryGetValue(pluginTypeId, out var installedVersion);
            var candidates = allCandidates;
            if (refusalRoot is not null && string.IsNullOrWhiteSpace(installedVersion))
            {
                var refused = allCandidates.Where(c => UnrecordedPluginTypes.IsUnder(refusalRoot, c)).ToList();
                if (refused.Count > 0)
                {
                    var removed = RemoveUnrecorded(pluginTypeId, refused, refusalRoot);
                    logger.LogWarning(
                        "'{PluginTypeId}' has no install record, so its {Count} version director(ies) in the install root are not loaded; "
                        + "{Removed} removed. Install the plugin again from its repository to use it.",
                        pluginTypeId, refused.Count, removed);
                    ledger?.RecordOccurrence(pluginTypeId, null, "no install record; not loaded");
                    candidates = allCandidates.Except(refused).ToList();
                    if (candidates.Count == 0)
                        continue;
                }
            }

            var winner = PickInstalledManifest(candidates, installedVersion);
            var onDisk = string.Join(", ", candidates.Select(c => DirectoryVersionOf(c)));

            if (winner is null)
            {
                ledger?.RecordOccurrence(pluginTypeId, null, $"the pinned version {installedVersion} is not on disk");
                logger.LogError(
                    "'{PluginTypeId}' is NOT loaded. The install record pins version {Installed}, and this "
                    + "node's plugin volume holds only [{OnDisk}]. Loading a different version would run code the "
                    + "host never installed, so nothing is loaded for this type. Re-install the pinned version, "
                    + "or repair this node's plugin volume.",
                    pluginTypeId, installedVersion, onDisk);
                continue;
            }

            if (candidates.Count > 1)
            {
                if (!string.IsNullOrWhiteSpace(installedVersion))
                {
                    logger.LogInformation(
                        "'{PluginTypeId}' resolved to the INSTALLED version {Winner} ('{WinnerDir}'); "
                        + "other version dirs present and ignored: [{OnDisk}].",
                        pluginTypeId, DirectoryVersionOf(winner), winner.DirectoryPath, onDisk);
                }
                else
                {
                    logger.LogWarning(
                        "'{PluginTypeId}' resolved to the HIGHEST version {Winner} ('{WinnerDir}') out of "
                        + "[{OnDisk}] because its installed version is (none recorded). An adopted or "
                        + "manually-dropped install resolves this way; a repository install should not.",
                        pluginTypeId, DirectoryVersionOf(winner), winner.DirectoryPath, onDisk);
                }
            }

            if (winner.DeploymentErrors is { Count: > 0 } deploymentErrors)
            {
                logger.LogError(
                    "Plugin '{PluginTypeId}' at '{Path}' declares a 'deployment' block that this build REFUSES; it will load with no "
                    + "workloads until the plugin is re-published against the current manifest schema. Errors: {Errors}",
                    winner.PluginTypeId, winner.DirectoryPath, string.Join(" | ", deploymentErrors));
            }

            installManifests.Add(winner);
        }

        var assemblyPaths = new List<string>();
        var resolvedEntriesByManifest = new Dictionary<InstalledPluginManifest, Reeve.Application.Versioning.PluginEntry.Resolved>();
        foreach (var installManifest in installManifests)
        {
            var resolution = entryResolutions[Path.GetFullPath(installManifest.DirectoryPath)].Entry;
            if (resolution is Reeve.Application.Versioning.PluginEntry.NotNative)
                continue;
            if (resolution is Reeve.Application.Versioning.PluginEntry.Refused refusal)
            {
                logger.LogWarning(
                    "Plugin '{PluginTypeId}' in '{Directory}' is not loaded: {Reason} (this host runs .NET {RuntimeMajor}, version {HostVersion}).",
                    installManifest.PluginTypeId, installManifest.DirectoryPath, refusal.Describe(), hostRuntime.Major, hostRuntime.HostVersion);
                ledger?.RecordOccurrence(installManifest.PluginTypeId,
                    PinOf(installedVersionByTypeId, installManifest.PluginTypeId), refusal.Reason);
                AuditLoadFireAndForget("plugin.load.rejected", installManifest.PluginTypeId, new
                {
                    pluginTypeId = installManifest.PluginTypeId,
                    reason = refusal.Reason,
                    requiredRuntimeMajor = refusal.RequiredRuntimeMajor,
                    requiredHostVersion = refusal.RequiredHostVersion?.ToString(),
                });
                continue;
            }
            var entry = (Reeve.Application.Versioning.PluginEntry.Resolved)resolution;
            resolvedEntriesByManifest[installManifest] = entry;
            WarnWhenFloorUnmet(installManifest.PluginTypeId, entry);
            if (!File.Exists(entry.EntryPath))
            {
                logger.LogWarning(
                    "Manifest in '{Directory}' declares dllAssetName '{Dll}' but the file is missing; skipping.",
                    installManifest.DirectoryPath, installManifest.DllAssetName);
                ledger?.RecordOccurrence(installManifest.PluginTypeId, null, "entry_dll_missing");
                continue;
            }
            if (!PluginAssemblyValidator.IsManagedAssembly(entry.EntryPath, out var invalidReason))
            {
                logger.LogWarning(
                    "Entry DLL '{Path}' is not a valid .NET assembly ({Reason}); skipping.",
                    entry.EntryPath, invalidReason);
                ledger?.RecordOccurrence(
                    installManifest.PluginTypeId,
                    invalidReason?.StartsWith("unreadable", StringComparison.Ordinal) == true
                        ? null
                        : PinOf(installedVersionByTypeId, installManifest.PluginTypeId),
                    "not_a_managed_assembly");
                continue;
            }
            assemblyPaths.Add(entry.EntryPath);
        }

        var separateInstallRoot = PluginOrphanArtifactBootReporter.ResolveReportableInstallRoot(_options);
        foreach (var root in roots)
            assemblyPaths.AddRange(InstalledPluginManifest.FindConventionAssemblies(root, manifestDirectories, separateInstallRoot));

        if (separateInstallRoot is not null && Directory.Exists(separateInstallRoot))
            foreach (var stray in InstalledPluginManifest.FindConventionAssemblies(separateInstallRoot, manifestDirectories, null))
                logger.LogError(
                    "Install root holds '{Assembly}' with no {Manifest} beside it; it is not loaded. Reinstall the plugin to get it back.",
                    stray, InstalledPluginManifest.FileName);

        var manifestByEntryDll = new Dictionary<string, InstalledPluginManifest>(StringComparer.Ordinal);
        foreach (var m in installManifests)
        {
            if (m.LoaderKind != PluginLoaderKind.Wasm)
            {
                if (resolvedEntriesByManifest.TryGetValue(m, out var resolved))
                    manifestByEntryDll[resolved.EntryPath] = m;
            }
        }

        foreach (var assemblyPath in assemblyPaths)
        {
            var pinOwner = manifestByEntryDll.GetValueOrDefault(assemblyPath);
            var pin = pinOwner is null ? null : PinOf(installedVersionByTypeId, pinOwner.PluginTypeId);
            var ownerTypeId = pinOwner?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath);

            if (!VerifyAssemblySignature(
                    assemblyPath, signingInfoByEntryPath,
                    pinOwner is not null && installedVersionByTypeId.ContainsKey(pinOwner.PluginTypeId) ? pinOwner.PluginTypeId : null,
                    out var signatureReason))
            {
                ledger?.RecordOccurrence(
                    ownerTypeId,
                    PluginSignatureVerifier.JudgesArtifact(signatureReason) ? pin : null,
                    "signature_rejected");
                continue;
            }

            PluginLoadContext loadContext;
            System.Reflection.Assembly assembly;
            try
            {
                loadContext = new PluginLoadContext(assemblyPath);
                assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to load plugin assembly '{Assembly}'.", assemblyPath);
                ledger?.RecordOccurrence(
                    ownerTypeId, PluginInstanceManager.IsReadFailure(ex) ? null : pin, $"assembly_load_failed: {ex.Message}");
                continue;
            }

            try
            {
                ReportCanonicalMapFailures(assembly, assemblyPath);

                var rejections = new List<string>();
                var censuses = new List<PluginFactoryDiscovery.TypeCensus>();
                var discovered = DiscoverValidatedFactories(assembly, assemblyPath, pinOwner, rejections, censuses);
                var loadedTypes = censuses[0].Types;
                if (censuses[0].PartialLoad is { } partialLoad)
                    ledger?.RecordOccurrence(ownerTypeId, pin, partialLoad);
                if (DeclineReason(rejections) is { } declined)
                {
                    ledger?.RecordOccurrence(ownerTypeId, pin, declined);
                    continue;
                }
                if (discovered.Count == 0 && pinOwner is not null)
                {
                    if (rejections.Count > 0)
                        ledger?.RecordOccurrence(pinOwner.PluginTypeId, pin, "factory_rejected: " + string.Join("; ", rejections));
                    else
                        ledger?.RecordNoFactory(pinOwner.PluginTypeId, pin);
                }

                foreach (var (factory, matchers) in discovered)
                {
                    var factoryPin = string.Equals(factory.PluginTypeId, pinOwner?.PluginTypeId, StringComparison.OrdinalIgnoreCase) ? pin : null;
                    if (factories.ContainsKey(factory.PluginTypeId))
                    {
                        logger.LogWarning("Duplicate plugin type ID '{PluginTypeId}' in '{Assembly}'. Skipping.", factory.PluginTypeId, assemblyPath);
                        ledger?.RecordOccurrence(factory.PluginTypeId, factoryPin, "duplicate plugin type id");
                        continue;
                    }

                    factories[factory.PluginTypeId] = loadContext.KeepAliveWith(factory);
                    ledger?.RecordFactory(factory.PluginTypeId, factoryPin);
                    logger.LogInformation("Loaded plugin type '{PluginTypeId}' ({DisplayName}) from '{Assembly}'.", factory.PluginTypeId, factory.DisplayName, assemblyPath);

                    allMatchers.AddRange(matchers);
                }

                var bootOnlyKinds = PluginFactoryDiscovery.BootOnlyPartKindsOf(loadedTypes);
                if (OwnerRunsInPool(ownerTypeId))
                    bootOnlyKinds &= ~BootOnlyPartKinds.Registrations;
                if (bootOnlyKinds != BootOnlyPartKinds.None)
                    ledger?.RecordBootOnlyParts(ownerTypeId, bootOnlyKinds, pin, loadContext);

                var workflowBlockRegTypes = PluginFactoryDiscovery.PartTypes<IWorkflowBlockRegistration>(loadedTypes);

                foreach (var wbrType in workflowBlockRegTypes)
                {
                    var owner = manifestByEntryDll.GetValueOrDefault(assemblyPath);
                    var ownerPluginTypeId = owner?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath);
                    var requestedFallback = owner?.Permissions ?? PluginManifestPermissions.Empty;
                    if (OwnerRunsInPool(ownerPluginTypeId))
                    {
                        pooledPartsOwners.TryAdd(
                            ownerPluginTypeId,
                            new PooledPartsOwner(ownerPluginTypeId, Path.GetFullPath(assemblyPath), pin, requestedFallback));
                        registrationOwnerTypeIds.Add(ownerPluginTypeId);
                        logger.LogInformation(
                            "The workflow-block registration '{Type}' of '{Assembly}' is not loaded in the backend: its owner plugin '{Owner}' runs in a pool.",
                            wbrType.Name, assemblyPath, ownerPluginTypeId);
                        continue;
                    }

                    var wbr = (IWorkflowBlockRegistration)Activator.CreateInstance(wbrType)!;
                    workflowBlockRegistrations.Add(
                        new PluginScopedWorkflowBlockRegistration(
                            loadContext.KeepAliveWith(wbr), ownerPluginTypeId, requestedFallback,
                            PluginBlockSource.Of(ownerPluginTypeId, owner?.Version)));
                    registrationOwnerTypeIds.Add(ownerPluginTypeId);
                    logger.LogInformation(
                        "Loaded grant-scoped workflow-block registration '{Type}' from '{Assembly}' (owner plugin '{Owner}').",
                        wbrType.Name, assemblyPath, ownerPluginTypeId);
                }

                var alertSubscriberTypes = PluginFactoryDiscovery.PartTypes<ISystemAlertSubscriber>(loadedTypes);

                foreach (var ast in alertSubscriberTypes)
                {
                    var owner = manifestByEntryDll.GetValueOrDefault(assemblyPath);
                    var ownerPluginTypeId = owner?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath);
                    var requestedFallback = owner?.Permissions ?? PluginManifestPermissions.Empty;
                    if (OwnerRunsInPool(ownerPluginTypeId))
                    {
                        pooledPartsOwners.TryAdd(
                            ownerPluginTypeId,
                            new PooledPartsOwner(ownerPluginTypeId, Path.GetFullPath(assemblyPath), pin, requestedFallback));
                        registrationOwnerTypeIds.Add(ownerPluginTypeId);
                        logger.LogInformation(
                            "The alert subscriber '{Type}' of '{Assembly}' is not loaded in the backend: its owner plugin '{Owner}' runs in a pool.",
                            ast.Name, assemblyPath, ownerPluginTypeId);
                        continue;
                    }

                    systemAlertSubscriberTypes.Add(loadContext.KeepAliveWith(new PluginAlertSubscriberType(ast, ownerPluginTypeId, requestedFallback)));
                    registrationOwnerTypeIds.Add(ownerPluginTypeId);
                    logger.LogInformation(
                        "Discovered grant-scoped system-alert subscriber '{Type}' from '{Assembly}' (owner plugin '{Owner}').",
                        ast.Name, assemblyPath, ownerPluginTypeId);
                }

                var triggerRegTypes = PluginFactoryDiscovery.PartTypes<ITriggerPluginRegistration>(loadedTypes);

                foreach (var trType in triggerRegTypes)
                {
                    var owner = manifestByEntryDll.GetValueOrDefault(assemblyPath);
                    var ownerPluginTypeId = owner?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath);
                    var requestedFallback = owner?.Permissions ?? PluginManifestPermissions.Empty;
                    if (OwnerRunsInPool(ownerPluginTypeId))
                    {
                        pooledPartsOwners.TryAdd(
                            ownerPluginTypeId,
                            new PooledPartsOwner(ownerPluginTypeId, Path.GetFullPath(assemblyPath), pin, requestedFallback));
                        registrationOwnerTypeIds.Add(ownerPluginTypeId);
                        logger.LogInformation(
                            "The trigger registration '{Type}' of '{Assembly}' is not loaded in the backend: its owner plugin '{Owner}' runs in a pool.",
                            trType.Name, assemblyPath, ownerPluginTypeId);
                        continue;
                    }

                    var tr = (ITriggerPluginRegistration)Activator.CreateInstance(trType)!;
                    triggerPluginRegistrations.Add(loadContext.KeepAliveWith(tr));
                    registrationOwnerTypeIds.Add(ownerPluginTypeId);
                    logger.LogInformation(
                        "Loaded trigger registration '{Type}' from '{Assembly}' (owner plugin '{Owner}').",
                        trType.Name, assemblyPath, ownerPluginTypeId);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Plugin code in '{Assembly}' threw while it was loaded.", assemblyPath);
                ledger?.RecordOccurrence(ownerTypeId, pin, $"plugin code threw: {ex.Message}");
            }
        }

        var instancelessPluginTypeIds = registrationOwnerTypeIds
            .Where(id => !factories.ContainsKey(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        _pooledPartsOwners = pooledPartsOwners.Values.ToArray();
        var matcherIndex = new DiscoveryMatcherIndex(allMatchers);
        return (factories, matcherIndex,
            workflowBlockRegistrations, systemAlertSubscriberTypes, triggerPluginRegistrations,
            instancelessPluginTypeIds);
    }

    private List<ValidatedFactory> DiscoverValidatedFactories(
        System.Reflection.Assembly assembly, string assemblyPath, InstalledPluginManifest? installed = null,
        List<string>? rejections = null, List<PluginFactoryDiscovery.TypeCensus>? censuses = null,
        List<IWorkflowBlockFactory>? blocks = null)
    {
        var discovered = new List<ValidatedFactory>();
        var scan = PluginFactoryDiscovery.ScanAssembly(assembly, assemblyPath, logger);
        rejections?.AddRange(scan.RegistrationFailures);
        censuses?.Add(scan.Census);
        if (scan.Census.DeclaresFactoriesWithoutRegistration)
            rejections?.Add("factories declared without a registration");

        var ownerTypeId = installed?.PluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath);
        if (ReadBlockDeclarations(scan.Census.Types, assemblyPath, ownerTypeId, blocks) is { } declined)
        {
            rejections?.Add(declined);
            return discovered;
        }

        foreach (var factory in scan.Factories)
        {
            if (PluginRepositoryService.IsReservedPluginTypeId(factory.PluginTypeId))
            {
                logger.LogError(
                    "Refusing plugin type '{PluginTypeId}' from '{Assembly}': it is reserved (an "
                    + "api/plugins route segment or the platform's own plugin type id). The type is NOT registered; rename it in the "
                    + "plugin and re-install it.",
                    factory.PluginTypeId, assemblyPath);
                rejections?.Add($"factory '{factory.PluginTypeId}' claims a reserved type id");
                continue;
            }

            var ownManifest = string.Equals(factory.PluginTypeId, installed?.PluginTypeId, StringComparison.OrdinalIgnoreCase)
                ? installed!.Permissions
                : null;
            var declaredMatchers = factory.DiscoveryMatchers.ToList();
            var validationErrors = PluginManifestValidator.Validate(
                factory, _oauthOptions.AllowNonPkcePluginTypes, ownManifest?.Hosts, declaredMatchers);
            if (validationErrors.Count > 0)
            {
                var errorSummary = string.Join("; ", validationErrors);
                logger.LogWarning(
                    "Plugin factory from '{Assembly}' failed manifest validation: {Errors}. Skipping.",
                    assemblyPath, errorSummary);
                rejections?.Add($"factory failed manifest validation: {errorSummary}");

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                        await writer.WriteAsync(new AppAuditEntry(
                            ActorUserId: null,
                            Action: "plugin.load.rejected",
                            EntityType: "PluginType",
                            Metadata: new
                            {
                                pluginTypeId = string.IsNullOrWhiteSpace(factory.PluginTypeId) ? null : factory.PluginTypeId,
                                validationError = errorSummary,
                            }));
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "Failed to write plugin.load.rejected audit entry (best-effort, non-fatal).");
                    }
                });

                continue;
            }

            discovered.Add(new ValidatedFactory(factory, DiscoveryMatcher.From(factory.PluginTypeId, declaredMatchers)));
        }

        if (discovered.Count == 0)
            ReportAssemblyContributedNoType(assemblyPath, installed?.PluginTypeId, scan.Census);

        return discovered;
    }

    private const string DeclinedPrefix = "declined: ";

    private static string? DeclineReason(IReadOnlyList<string> rejections) =>
        rejections.FirstOrDefault(r => r.StartsWith(DeclinedPrefix, StringComparison.Ordinal));

    private bool OwnerRunsInPool(string ownerPluginTypeId) => pooledTypes?.RunsInPool(ownerPluginTypeId) == true;

    private string? ReadBlockDeclarations(
        IReadOnlyList<Type> loadedTypes, string assemblyPath, string ownerPluginTypeId, List<IWorkflowBlockFactory>? blocks = null)
    {
        if (OwnerRunsInPool(ownerPluginTypeId))
            return null;

        foreach (var registrationType in PluginFactoryDiscovery.PartTypes<IWorkflowBlockRegistration>(loadedTypes))
        {
            try
            {
                var registration = (IWorkflowBlockRegistration)Activator.CreateInstance(registrationType)!;
                foreach (var factory in registration.GetWorkflowBlockFactories())
                {
                    _ = BlockShape.FromPlugin(factory, typeRegistry);
                    blocks?.Add(factory);
                }
            }
            catch (Exception ex)
            {
                var reason = (ex as System.Reflection.TargetInvocationException)?.InnerException?.Message ?? ex.Message;
                logger.LogError(ex,
                    "Declining plugin '{Assembly}': its block registration '{Type}' is refused: {Reason}",
                    assemblyPath, registrationType.FullName, reason);
                return $"{DeclinedPrefix}block registration '{registrationType.Name}' is refused: {reason}";
            }
        }

        return null;
    }

    private void ReportAssemblyContributedNoType(
        string assemblyPath, string? installedPluginTypeId, PluginFactoryDiscovery.TypeCensus census)
    {
        if (census.DeclaresFactoriesWithoutRegistration)
        {
            logger.LogWarning(
                "Installed plugin '{PluginTypeId}' contributes no plugin type: '{Assembly}' declares factories "
                + "but no IPluginRegistration (see the preceding warning). Re-install a build of this plugin that "
                + "declares one; installs of such an artifact are refused from now on.",
                installedPluginTypeId ?? "(no install manifest)", assemblyPath);
            return;
        }

        if (census.RegistrationTypes.Count > 0 || census.FactoryTypes.Count > 0)
        {
            logger.LogWarning(
                "Plugin assembly '{Assembly}' (installed as '{PluginTypeId}') contributes no plugin type: it exports "
                + "{RegistrationCount} IPluginRegistration and {FactoryCount} IPluginFactory implementation(s), and "
                + "none of them yielded a factory that passed manifest validation — see the validation warnings above. "
                + "Until that is fixed the type stays absent from this host after every restart.",
                assemblyPath, installedPluginTypeId ?? "(no install manifest)",
                census.RegistrationTypes.Count, census.FactoryTypes.Count);
            return;
        }

        if (installedPluginTypeId is not null)
        {
            logger.LogWarning(
                "Installed plugin '{PluginTypeId}' contributes no plugin type: its assembly '{Assembly}' exports no "
                + "IPluginRegistration and no IPluginFactory implementation at all. A block-only or trigger-only "
                + "plugin does this legitimately; otherwise the installed artifact is not the plugin it claims to be, "
                + "and this type will be missing from this host until the install is repaired.",
                installedPluginTypeId, assemblyPath);
            return;
        }

        logger.LogDebug(
            "Plugin assembly '{Assembly}' exports no IPluginRegistration and no IPluginFactory implementation, and no "
            + "install manifest claims it; it contributes no plugin type (a dependency DLL matching the plugin naming "
            + "convention does this).",
            assemblyPath);
    }

    internal sealed record NativeFactoryLoadResult(IPluginFactory? Factory, string? DeclineReason, bool JudgesArtifact = false)
    {
        public bool RepeatsOnBoot { get; init; } = JudgesArtifact;

        public BootOnlyPartKinds BootOnlyParts { get; init; }

        public IReadOnlyList<DiscoveryMatcher> Matchers { get; init; } = [];

        public string? PartialLoad { get; init; }

        public IReadOnlyList<IWorkflowBlockFactory> Blocks { get; init; } = [];

        internal PooledPartsOwner? PooledOwner { get; init; }

        internal bool DeclaresPooledParts { get; init; }

        public IReadOnlyList<PluginAlertSubscriberType> AlertSubscribers { get; init; } = [];
    }

    private sealed record ValidatedFactory(IPluginFactory Factory, IReadOnlyList<DiscoveryMatcher> Matchers);

    internal sealed record NativeRegistrationInspection(
        bool Inspected, bool DeclaresFactoriesWithoutRegistration, IReadOnlyList<string> FactoryTypeNames)
    {
        public string? DeclinedReason { get; init; }

        public IReadOnlyList<PluginConfigHostFault> HostFaults { get; init; } = [];
    }

    internal NativeRegistrationInspection InspectNativeRegistration(
        string assemblyPath, string? pluginTypeId = null, IReadOnlyCollection<string>? manifestHosts = null)
    {
        var checksHosts = pluginTypeId is not null && PluginConfigHostToken.AnyIn(manifestHosts);
        PluginLoadContext? context = null;
        try
        {
            context = new PluginLoadContext(assemblyPath, "inspect-" + Guid.NewGuid().ToString("N"));
            var assembly = context.LoadFromAssemblyPath(assemblyPath);
            var census = PluginFactoryDiscovery.CensusTypes(assembly, assemblyPath, logger);

            return new NativeRegistrationInspection(
                Inspected: true,
                census.DeclaresFactoriesWithoutRegistration,
                census.FactoryTypeNames)
            {
                DeclinedReason = ReadBlockDeclarations(
                    census.Types, assemblyPath, pluginTypeId ?? Path.GetFileNameWithoutExtension(assemblyPath)),
                HostFaults = checksHosts ? ConfigHostFaults(assembly, assemblyPath, pluginTypeId!, manifestHosts!, logger) : [],
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Install gate: could not inspect '{Assembly}'; its registration check is skipped and a release whose host tokens name config fields is refused.",
                assemblyPath);
            return new NativeRegistrationInspection(Inspected: false, false, [])
            {
                HostFaults = checksHosts ? [PluginConfigHostFault.UninspectableArtifact(ex)] : [],
            };
        }
        finally
        {
            try { context?.Unload(); }
            catch (Exception ex) { logger.LogDebug(ex, "Install gate: unloading the inspection context for '{Assembly}' failed (non-fatal).", assemblyPath); }
        }
    }

    internal static IReadOnlyList<PluginConfigHostFault> ConfigHostFaults(
        System.Reflection.Assembly assembly, string assemblyPath, string pluginTypeId, IReadOnlyCollection<string> manifestHosts, ILogger logger) =>
        ConfigHostFaults(PluginFactoryDiscovery.ScanAssembly(assembly, assemblyPath, logger), pluginTypeId, manifestHosts);

    internal static IPluginFactory? FactoryFor(PluginFactoryDiscovery.Scan scan, string pluginTypeId) =>
        scan.Factories.FirstOrDefault(f => string.Equals(f.PluginTypeId, pluginTypeId, StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<PluginConfigHostFault> ConfigHostFaults(
        PluginFactoryDiscovery.Scan scan, string pluginTypeId, IReadOnlyCollection<string> manifestHosts)
    {
        if (FactoryFor(scan, pluginTypeId) is { } factory)
            return PluginConfigHostToken.FactoryFaults(factory, manifestHosts);
        return scan.RegistrationFailures.Count > 0
            ? [PluginConfigHostFault.RegistrationThrew(scan.RegistrationFailures)]
            : [PluginConfigHostFault.NoFactoryFor(pluginTypeId)];
    }

    internal NativeFactoryLoadResult LoadInstalledNativeFactory(InstalledPluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.LoaderKind != PluginLoaderKind.Native)
        {
            return new NativeFactoryLoadResult(null, "not_native", JudgesArtifact: true);
        }

        var resolution = manifest.ResolveEntry(hostRuntime);
        if (resolution.Entry is Reeve.Application.Versioning.PluginEntry.Refused refusal)
            return new NativeFactoryLoadResult(null, refusal.Describe(), JudgesArtifact: true);
        if (resolution.Entry is not Reeve.Application.Versioning.PluginEntry.Resolved selectedEntry)
            return new NativeFactoryLoadResult(null, "not_native", JudgesArtifact: true);
        WarnWhenFloorUnmet(manifest.PluginTypeId, selectedEntry);
        var assemblyPath = selectedEntry.EntryPath;
        if (string.IsNullOrWhiteSpace(manifest.DllAssetName) || !File.Exists(assemblyPath))
        {
            logger.LogWarning(
                "Native hot-registration: manifest in '{Directory}' declares dllAssetName '{Dll}' but the file is missing; not registering the type.",
                manifest.DirectoryPath, manifest.DllAssetName);
            return new NativeFactoryLoadResult(null, "entry_dll_missing");
        }

        if (!PluginAssemblyValidator.IsManagedAssembly(assemblyPath, out var invalidReason))
        {
            logger.LogWarning(
                "Native hot-registration: entry DLL '{Path}' is not a valid .NET assembly ({Reason}); not registering the type.",
                assemblyPath, invalidReason);
            return new NativeFactoryLoadResult(
                null, "not_a_managed_assembly",
                JudgesArtifact: invalidReason?.StartsWith("unreadable", StringComparison.Ordinal) != true);
        }

        string? installedOwner = null;
        if (_options.RequireSignature)
        {
            if (HasInstallationRecord(manifest.PluginTypeId) is not { } hasRecord)
            {
                AuditLoadFireAndForget("plugin.signature.rejected", manifest.PluginTypeId,
                    new { pluginTypeId = manifest.PluginTypeId, reason = PluginSignatureVerifier.SigningInfoUnavailable });
                return new NativeFactoryLoadResult(
                    null, PluginSignatureVerifier.SigningInfoUnavailable,
                    JudgesArtifact: PluginSignatureVerifier.JudgesArtifact(PluginSignatureVerifier.SigningInfoUnavailable));
            }

            installedOwner = hasRecord ? manifest.PluginTypeId : null;
        }

        if (!VerifyAssemblySignature(assemblyPath, LoadSigningInfo(manifest.DirectoryPath,
                new Dictionary<string, Reeve.Application.Versioning.PluginEntryResolution>(StringComparer.Ordinal)
                {
                    [Path.GetFullPath(manifest.DirectoryPath)] = resolution,
                }), installedOwner, out var signatureReason))
        {
            return new NativeFactoryLoadResult(
                null, "signature_rejected",
                JudgesArtifact: PluginSignatureVerifier.JudgesArtifact(signatureReason));
        }

        PluginLoadContext loadContext;
        System.Reflection.Assembly assembly;
        try
        {
            loadContext = new PluginLoadContext(assemblyPath);
            assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Native hot-registration: failed to load plugin assembly '{Assembly}' for '{PluginTypeId}'.",
                assemblyPath, manifest.PluginTypeId);
            return new NativeFactoryLoadResult(
                null, "assembly_load_failed", JudgesArtifact: !PluginInstanceManager.IsReadFailure(ex));
        }

        string? partialLoad = null;

        try
        {
            ReportCanonicalMapFailures(assembly, assemblyPath);

            var rejections = new List<string>();
            var censuses = new List<PluginFactoryDiscovery.TypeCensus>();
            var blocks = new List<IWorkflowBlockFactory>();
            var candidates = DiscoverValidatedFactories(assembly, assemblyPath, manifest, rejections, censuses, blocks);
            partialLoad = censuses[0].PartialLoad;
            var declaredParts = PluginFactoryDiscovery.BootOnlyPartKindsOf(censuses[0].Types);
            var pooledOwner = PooledOwnerOf(manifest, assemblyPath);
            var declaresPooledParts = pooledOwner is not null
                && PluginFactoryDiscovery.BootOnlyPartKindsOf(censuses[0].Types) != BootOnlyPartKinds.None;
            if (pooledOwner is not null)
                declaredParts &= ~BootOnlyPartKinds.Registrations;

            if (candidates.Count == 0 && rejections.Count > 0)
            {
                return new NativeFactoryLoadResult(
                    null, "factory_rejected: " + string.Join("; ", rejections), JudgesArtifact: true) { PartialLoad = partialLoad };
            }

            if (candidates.Count == 0)
            {
                logger.LogInformation(
                    "Native hot-registration: assembly '{Assembly}' exports no valid IPluginFactory (a registration-only plugin exports none); no type registered for '{PluginTypeId}'.",
                    assemblyPath, manifest.PluginTypeId);
                return new NativeFactoryLoadResult(null, "no_plugin_factory")
                {
                    PartialLoad = partialLoad,
                    BootOnlyParts = declaredParts,
                    Blocks = KeptBlocks(blocks, manifest, loadContext),
                    PooledOwner = pooledOwner,
                    DeclaresPooledParts = declaresPooledParts,
                    AlertSubscribers = pooledOwner is null ? KeptAlertSubscribers(censuses[0].Types, manifest, loadContext) : [],
                };
            }

            var match = candidates.FirstOrDefault(
                f => string.Equals(f.Factory.PluginTypeId, manifest.PluginTypeId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                logger.LogWarning(
                    "Native hot-registration: assembly '{Assembly}' declares plugin type(s) [{Declared}] but its manifest declares '{PluginTypeId}'; refusing to register a mismatched factory under the manifest's id.",
                    assemblyPath, string.Join(", ", candidates.Select(f => f.Factory.PluginTypeId)), manifest.PluginTypeId);
                return new NativeFactoryLoadResult(null, "plugin_type_id_mismatch", JudgesArtifact: true) { PartialLoad = partialLoad };
            }

            return new NativeFactoryLoadResult(loadContext.KeepAliveWith(match.Factory), null)
            {
                BootOnlyParts = declaredParts,
                Matchers = match.Matchers,
                PartialLoad = partialLoad,
                Blocks = KeptBlocks(blocks, manifest, loadContext),
                PooledOwner = pooledOwner,
                DeclaresPooledParts = declaresPooledParts,
                AlertSubscribers = pooledOwner is null ? KeptAlertSubscribers(censuses[0].Types, manifest, loadContext) : [],
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Native hot-registration: plugin code in '{Assembly}' threw while its factories were read for '{PluginTypeId}'.",
                assemblyPath, manifest.PluginTypeId);
            return new NativeFactoryLoadResult(null, "assembly_load_failed", JudgesArtifact: true)
            {
                RepeatsOnBoot = false,
                PartialLoad = partialLoad,
            };
        }
    }

    private PooledPartsOwner? PooledOwnerOf(InstalledPluginManifest manifest, string assemblyPath) =>
        OwnerRunsInPool(manifest.PluginTypeId)
            ? new PooledPartsOwner(manifest.PluginTypeId, Path.GetFullPath(assemblyPath), manifest.Version, manifest.Permissions)
            : null;

    private static IReadOnlyList<IWorkflowBlockFactory> KeptBlocks(
        IEnumerable<IWorkflowBlockFactory> blocks, InstalledPluginManifest manifest, PluginLoadContext loadContext) =>
        blocks
            .Select(block => (IWorkflowBlockFactory)loadContext.KeepAliveWith(new PluginScopedWorkflowBlockFactory(
                block, manifest.PluginTypeId, manifest.Permissions, PluginBlockSource.Of(manifest.PluginTypeId, manifest.Version))))
            .ToArray();

    private static IReadOnlyList<PluginAlertSubscriberType> KeptAlertSubscribers(
        IReadOnlyList<Type> loadedTypes, InstalledPluginManifest manifest, PluginLoadContext loadContext) =>
        PluginFactoryDiscovery.PartTypes<ISystemAlertSubscriber>(loadedTypes)
            .Select(type => loadContext.KeepAliveWith(new PluginAlertSubscriberType(type, manifest.PluginTypeId, manifest.Permissions)))
            .ToArray();

    private void WarnWhenFloorUnmet(string pluginTypeId, Reeve.Application.Versioning.PluginEntry.Resolved entry)
    {
        if (entry.UnmetFloor is not { } floor)
            return;
        logger.LogWarning(
            "Plugin '{PluginTypeId}' loads build {Framework} although it asks for backend >= {Floor} and this host is {HostVersion} (compatibility is set to warn).",
            pluginTypeId, entry.Build?.TargetFramework, floor, hostRuntime.HostVersion);
        AuditLoadFireAndForget("plugin.compatibility.warned", pluginTypeId, new
        {
            pluginTypeId,
            reason = $"requires backend >= {floor}; running host is {hostRuntime.HostVersion}",
            targetFramework = entry.Build?.TargetFramework,
        });
    }

    private void AuditLoadFireAndForget(string action, string pluginTypeId, object metadata) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                await writer.WriteAsync(new AppAuditEntry(
                    ActorUserId: null, Action: action, EntityType: "PluginType", Metadata: metadata));
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to write the {Action} audit entry for {PluginTypeId}.", action, pluginTypeId);
            }
        });

    internal sealed record DllSigningInfo(
        Guid InstallationId,
        SignatureStatus StoredStatus,
        string? ManifestSignature,
        string? ManifestSignedBy,
        IReadOnlyList<SigningKeyCandidate> Candidates);

    internal static PluginRepositoryRelease? PickReleaseForInstalledVersion(
        IEnumerable<PluginRepositoryRelease> candidates,
        string? installedVersion)
    {
        var list = candidates as IList<PluginRepositoryRelease> ?? candidates.ToList();
        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            var exact = list.FirstOrDefault(
                r => string.Equals(r.Version, installedVersion, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }
        }
        return PluginReleaseOrdering.PickLatest(list);
    }

    internal static InstalledPluginManifest? PickInstalledManifest(
        IEnumerable<InstalledPluginManifest> candidates,
        string? installedVersion)
    {
        var list = candidates as IList<InstalledPluginManifest> ?? candidates.ToList();
        if (list.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            var byDirectory = list.FirstOrDefault(m => string.Equals(
                Path.GetFileName(m.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                installedVersion,
                StringComparison.Ordinal));
            if (byDirectory != null)
                return byDirectory;

            var byManifest = list.FirstOrDefault(
                m => string.Equals(m.Version, installedVersion, StringComparison.OrdinalIgnoreCase));
            if (byManifest != null)
                return byManifest;

            return null;
        }

        var highest = list[0];
        for (var i = 1; i < list.Count; i++)
        {
            if (CompareInstalledVersions(list[i].Version, highest.Version) > 0)
                highest = list[i];
        }
        return highest;
    }

    private static string DirectoryVersionOf(InstalledPluginManifest m)
    {
        var leaf = Path.GetFileName(
            m.DirectoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrWhiteSpace(leaf) ? (m.Version ?? "?") : leaf;
    }

    internal static int CompareInstalledVersions(string? a, string? b)
    {
        var okA = SemVer.TryParse(a, out var pa);
        var okB = SemVer.TryParse(b, out var pb);
        if (okA && okB) return pa.CompareTo(pb);
        if (okA) return 1;
        if (okB) return -1;
        return string.CompareOrdinal(a ?? string.Empty, b ?? string.Empty);
    }

    private Dictionary<string, string> ReadInstalledVersionsByTypeId()
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            return LoadInstalledVersionsByTypeId(scope.ServiceProvider.GetRequiredService<ReeveDbContext>());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not read 'plugin_installations'; the boot stops rather than guess which version of each plugin was installed.");
            throw;
        }
    }

    private int RemoveUnrecorded(string pluginTypeId, IReadOnlyList<InstalledPluginManifest> refused, string refusalRoot) =>
        UnrecordedPluginTypes.Remove(pluginTypeId, refused, refusalRoot, logger);

    private static string? PinOf(Dictionary<string, string> installedVersionByTypeId, string pluginTypeId) =>
        installedVersionByTypeId.TryGetValue(pluginTypeId, out var pinned) && !string.IsNullOrWhiteSpace(pinned)
            ? pinned
            : null;

    private static List<string> ExistingRoots(IReadOnlyList<string> pluginRoots) => pluginRoots
        .Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(Path.GetFullPath)
        .Distinct(StringComparer.Ordinal)
        .Where(Directory.Exists)
        .ToList();

    internal static Dictionary<string, string> LoadInstalledVersionsByTypeId(ReeveDbContext db)
        => db.PluginInstallations
            .AsNoTracking()
            .ToList()
            .GroupBy(i => i.PluginTypeId?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Select(group => PluginInstallationPrecedence.Pick(group, group.Key))
            .OfType<PluginInstallation>()
            .ToDictionary(i => i.PluginTypeId.Trim(), i => i.InstalledVersion, StringComparer.OrdinalIgnoreCase);

    internal static string SigningKeyOf(bool manifestOnDisk, Reeve.Application.Versioning.PluginEntry.Resolved entry) =>
        manifestOnDisk
            ? Path.GetFullPath(entry.EntryPath)
            : Path.GetFileName(entry.EntryPath).ToLowerInvariant();

    internal Dictionary<string, DllSigningInfo> LoadSigningInfo(
        string pluginDirectory,
        IReadOnlyDictionary<string, Reeve.Application.Versioning.PluginEntryResolution>? entryResolutions = null)
    {
        var result = new Dictionary<string, DllSigningInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var trusted = trustedKeysSource.ReadAsync().GetAwaiter().GetResult();

            var installations = db.PluginInstallations
                .AsNoTracking()
                .ToList()
                .GroupBy(i => i.PluginTypeId?.Trim() ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(group => PluginInstallationPrecedence.Pick(group, group.Key))
                .OfType<PluginInstallation>()
                .ToList();
            var diskManifests = InstalledPluginManifest.ScanInstallRoot(pluginDirectory);
            var repositories = db.PluginRepositories.AsNoTracking().ToList().ToDictionary(r => r.Id);
            var repoReleases = installations.Any(i => string.IsNullOrWhiteSpace(i.ArtifactManifestJson))
                ? db.PluginRepositoryReleases.AsNoTracking().ToList()
                : [];

            foreach (var installation in installations)
            {
                try
                {
                    var typeId = installation.PluginTypeId.Trim();
                    var release = string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
                        ? PickReleaseForInstalledVersion(
                            repoReleases.Where(r => ManifestDeclaresPluginType(r.ManifestJson, typeId)), installation.InstalledVersion)
                        : null;
                    var manifestJson = string.IsNullOrWhiteSpace(installation.ArtifactManifestJson)
                        ? release?.ManifestJson
                        : installation.ArtifactManifestJson;
                    if (manifestJson is null)
                        continue;

                    var installedManifest = PickInstalledManifest(
                        diskManifests.Where(m => m.PluginTypeId.Equals(typeId, StringComparison.OrdinalIgnoreCase)),
                        installation.InstalledVersion);
                    var entry = installedManifest is null
                        ? Reeve.Application.Versioning.PluginEntryResolver.ResolveManifest(manifestJson, hostRuntime).Entry
                        : (entryResolutions is not null
                            && entryResolutions.TryGetValue(Path.GetFullPath(installedManifest.DirectoryPath), out var cached)
                                ? cached
                                : installedManifest.ResolveEntry(hostRuntime)).Entry;
                    if (entry is not Reeve.Application.Versioning.PluginEntry.Resolved selectedEntry)
                        continue;

                    var repository = repositories.GetValueOrDefault(installation.RepositoryId);
                    if (SigningInfoOf(installation, manifestJson, repository, trusted, selectedEntry) is { } info)
                        result[SigningKeyOf(installedManifest is not null, selectedEntry)] = info;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not build the signing information of '{PluginTypeId}'.", installation.PluginTypeId);
                }
            }
        }
        catch (InvalidOperationException ex) when (!DatabaseContention.IsDatabaseFault(ex))
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load plugin signing information; under RequireSignature every installed type's DLL is refused.");
        }

        return result;
    }

    internal static DllSigningInfo? SigningInfoOf(
        PluginInstallation installation,
        string? manifestJson,
        PluginRepository? repository,
        TrustedKeysConfig trusted,
        Reeve.Application.Versioning.PluginEntry.Resolved selected)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
            return null;

        using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
        string? signedBy = doc.RootElement.TryGetProperty("signedBy", out var sb) && sb.ValueKind == System.Text.Json.JsonValueKind.String
            ? sb.GetString()
            : null;
        var candidates = SigningCandidatesOf(installation, repository, trusted);

        return new DllSigningInfo(
            installation.Id, installation.SignatureStatus, SignatureOfSelectedBuild(manifestJson, selected), signedBy, candidates);
    }

    /// <summary>
    /// The keys an installed artefact may verify under, native or WASM alike: the repository's pin and the operator's
    /// trusted keys, minus the revoked ones, and for a sideloaded install with no repository the key it verified under at
    /// install unless that key has since been revoked. Never a key the artefact's own manifest names.
    /// </summary>
    internal static List<SigningKeyCandidate> SigningCandidatesOf(
        PluginInstallation installation, PluginRepository? repository, TrustedKeysConfig trusted)
    {
        var candidates = PluginSigningKeyResolver.Resolve(repository?.PublicKeyEd25519, repository?.SignedByIdentifier, trusted).ToList();
        if (repository is null
            && installation.VerifyingPublicKeyEd25519?.Trim() is { Length: > 0 } storedRaw
            && PluginManifestSignatureValidator.CanonicalPublicKey(storedRaw) is var stored
            && !trusted.Revoked.Contains(stored)
            && candidates.TrueForAll(c => c.PublicKeyEd25519 != stored))
        {
            candidates.Insert(0, new SigningKeyCandidate(stored, null));
        }

        return candidates;
    }

    internal static string? SignatureOfSelectedBuild(string releaseManifestJson, Reeve.Application.Versioning.PluginEntry.Resolved selected)
    {
        var reading = Reeve.Application.Versioning.PluginBuildsReader.Read(releaseManifestJson);
        return reading.IsList
            ? reading.Builds.FirstOrDefault(build => string.Equals(build.TargetFramework, selected.Build?.TargetFramework, StringComparison.Ordinal))?.Signature
            : Reeve.Application.Versioning.PluginEntryResolver.ReadRelease(releaseManifestJson).Signature;
    }

    private bool? HasInstallationRecord(string pluginTypeId)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            return LoadInstalledVersionsByTypeId(db).ContainsKey(pluginTypeId.Trim());
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the installation record of '{PluginTypeId}'.", pluginTypeId);
            return null;
        }
    }

    private static bool ManifestDeclaresPluginType(string manifestJson, string pluginTypeId)
    {
        if (string.IsNullOrWhiteSpace(manifestJson) || string.IsNullOrWhiteSpace(pluginTypeId))
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(manifestJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("pluginTypeId", out var id)
                   && id.ValueKind == System.Text.Json.JsonValueKind.String
                   && string.Equals(id.GetString(), pluginTypeId, StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    internal bool VerifyAssemblySignature(
        string assemblyPath, Dictionary<string, DllSigningInfo> signingInfoByDllName, string? installedOwnerTypeId,
        out string? rejectReason)
    {
        rejectReason = null;
        var dllName = Path.GetFileName(assemblyPath).ToLowerInvariant();
        if (!signingInfoByDllName.TryGetValue(Path.GetFullPath(assemblyPath), out var info)
            && !signingInfoByDllName.TryGetValue(dllName, out info))
        {
            if (installedOwnerTypeId is not null && _options.RequireSignature)
            {
                rejectReason = PluginSignatureVerifier.SigningInfoMissing;
                logger.LogWarning(
                    "Refusing to load '{Assembly}' — its type is installed but no signing information was found for it. RequireSignature=true.",
                    assemblyPath);
                AuditLoadFireAndForget(
                    "plugin.signature.rejected", installedOwnerTypeId, new { pluginTypeId = installedOwnerTypeId, dllName, reason = rejectReason });
                return false;
            }

            return true;
        }

        var result = PluginSignatureVerifier.VerifyBuild(
            assemblyPath,
            info.ManifestSignature,
            info.ManifestSignedBy,
            info.Candidates);

        var statusChanged = result.Status != info.StoredStatus;
        if (statusChanged)
        {
            var installationId = info.InstallationId;
            var newStatus = result.Status;
            var pubKey = result.VerifyingPublicKeyEd25519;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                    var installation = await db.PluginInstallations.FindAsync(installationId);
                    if (installation != null)
                    {
                        installation.SetSignature(newStatus, pubKey);
                        await db.SaveChangesAsync();
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to persist updated signature status for installation {InstallationId} (best-effort, non-fatal).", installationId);
                }
            });
        }

        if (_options.RequireSignature && result.Status != SignatureStatus.Verified)
        {
            var reason = result.Reason ?? "signature_invalid";
            rejectReason = reason;
            logger.LogWarning(
                "Refusing to load '{Assembly}' — signature verification failed ({Reason}). RequireSignature=true.",
                assemblyPath, reason);

            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await writer.WriteAsync(new AppAuditEntry(
                        ActorUserId: null,
                        Action: "plugin.signature.rejected",
                        EntityType: "PluginInstallation",
                        EntityId: info.InstallationId,
                        Metadata: new { dllName, reason }));
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to write plugin.signature.rejected audit entry for {DllName} (best-effort, non-fatal).", dllName);
                }
            });

            return false;
        }

        if (result.Status == SignatureStatus.Verified)
        {
            logger.LogInformation("DLL '{Assembly}' signature verified.", assemblyPath);
        }

        if (statusChanged)
        {
            var action = result.Status switch
            {
                SignatureStatus.Verified => "plugin.signature.verified",
                SignatureStatus.Unsigned => "plugin.signature.unsigned",
                _ => "plugin.signature.rejected",
            };
            var previousStatus = info.StoredStatus.ToString();
            var status = result.Status.ToString();
            var reason = result.Reason;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopeFactory.CreateScope();
                    var writer = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
                    await writer.WriteAsync(new AppAuditEntry(
                        ActorUserId: null,
                        Action: action,
                        EntityType: "PluginInstallation",
                        EntityId: info.InstallationId,
                        Metadata: new { dllName, previousStatus, status, reason }));
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to write {Action} audit entry for {DllName} (best-effort, non-fatal).", action, dllName);
                }
            });
        }

        return true;
    }

    private static readonly string[] CanonicalMapTypeNames =
    [
        "Reeve.PluginAuthoring.Values.ValueMap`1",
        "Reeve.PluginAuthoring.Commands.WireMap`1",
    ];

    internal readonly record struct CanonicalMapInitFailure(string TypeName, string Message);

    internal static IReadOnlyList<CanonicalMapInitFailure> ForceCanonicalMapInitialization(
        System.Reflection.Assembly assembly)
    {
        var failures = new List<CanonicalMapInitFailure>();

        Type?[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (System.Reflection.ReflectionTypeLoadException ex)
        {
            types = ex.Types;
        }

        foreach (var type in types)
        {
            if (type is null || !type.IsClass || type.ContainsGenericParameters) continue;
            if (!DeclaresCanonicalMapField(type)) continue;

            try
            {
                System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            }
            catch (TypeInitializationException ex)
            {
                failures.Add(new CanonicalMapInitFailure(
                    type.FullName ?? type.Name,
                    ex.InnerException?.Message ?? ex.Message));
            }
            catch (Exception ex)
            {
                failures.Add(new CanonicalMapInitFailure(type.FullName ?? type.Name, ex.Message));
            }
        }

        return failures;
    }

    private static bool DeclaresCanonicalMapField(Type type)
    {
        const System.Reflection.BindingFlags Flags =
            System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.DeclaredOnly;

        System.Reflection.FieldInfo[] fields;
        try
        {
            fields = type.GetFields(Flags);
        }
        catch (Exception)
        {
            return false;
        }

        foreach (var field in fields)
        {
            Type fieldType;
            try
            {
                fieldType = field.FieldType;
            }
            catch (Exception)
            {
                continue;
            }

            if (!fieldType.IsGenericType) continue;

            var definition = fieldType.GetGenericTypeDefinition().FullName;
            if (definition is not null && Array.IndexOf(CanonicalMapTypeNames, definition) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private void ReportCanonicalMapFailures(System.Reflection.Assembly assembly, string assemblyPath)
    {
        IReadOnlyList<CanonicalMapInitFailure> failures;
        try
        {
            failures = ForceCanonicalMapInitialization(assembly);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Canonical-map initialisation probe failed for '{Assembly}' (non-fatal).", assemblyPath);
            return;
        }

        foreach (var failure in failures)
        {
            logger.LogError(
                "SDK canonical-token drift in '{Assembly}': the static initialiser of '{TypeName}' threw, so that "
                + "type is permanently unusable for this process — every canonical command and discovery mapping "
                + "declared on it will fail, not just the capability whose token changed. This plugin was built "
                + "against an older Reeve SDK whose canonical token VALUES were inlined at compile time and are no "
                + "longer accepted by this host's *Tokens.All. Rebuild and re-release the plugin against the current "
                + "SDK. Rejected by: {Message}",
                assemblyPath, failure.TypeName, failure.Message);
        }
    }
}
