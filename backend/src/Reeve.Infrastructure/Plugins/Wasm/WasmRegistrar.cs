using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Common;
using Reeve.Application.Plugins;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Hosts;

using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal interface IWasmRegistrar
{
    Task<WasmRegisterOutcome> RegisterOrReplaceAsync(InstalledPluginManifest manifest, string? version, CancellationToken ct);

    Task<WasmRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, RegistryCommit commit, CancellationToken ct);

    bool EvictType(string pluginTypeId);

    Task<IReadOnlyList<PluginConfigHostFault>> ConfigHostFaultsAsync(string modulePath, IReadOnlyCollection<string> manifestHosts, CancellationToken ct);

    IReadOnlySet<string>? GetRegisteredBlockIds(string pluginTypeId);

    void ForgetRegisteredBlockIds(string pluginTypeId);

    bool IsRegisteredFromDirectory(string pluginTypeId, string directory);
}

internal sealed partial class WasmRegistrar(
    IWasmRuntime runtime,
    PluginRegistry pluginRegistry,
    WorkflowBlockRegistry workflowBlockRegistry,
    TriggerPluginRegistry triggerPluginRegistry,
    IServiceScopeFactory scopeFactory,
    ILoggerFactory loggerFactory,
    IOptions<PluginsOptions> pluginsOptions,
    ILogger<WasmRegistrar> logger,
    ITargetableTypes targetable,
    IWorkflowTypeRegistry typeRegistry,
    PluginRuntimeRecords runtimeRecords,
    Reeve.Application.Versioning.IHostRuntimeVersion hostRuntime) : IWasmRegistrar
{
    private const string IdHeldByNonWasmFactoryCode = "id_held_by_non_wasm_factory";

    private readonly PluginsOptions _options = pluginsOptions.Value;

    public Task<IReadOnlyList<PluginConfigHostFault>> ConfigHostFaultsAsync(
        string modulePath, IReadOnlyCollection<string> manifestHosts, CancellationToken ct) =>
        WasmManifestGate.DescribeConfigHostFaultsAsync(runtime, modulePath, manifestHosts, logger, ct);

    private readonly Lock _writeLock = new();

    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _blockIdsByPlugin =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _registeredDirectoryByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, WasmBlockModuleSlot> _blockSlotByPlugin =
        new(StringComparer.OrdinalIgnoreCase);

    public Task<WasmRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, CancellationToken ct) =>
        RegisterOrReplaceAsync(manifest, version, RegistryCommits.Immediate, ct);

    public async Task<WasmRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, RegistryCommit commit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var prepared = await PrepareAsync(manifest, version, ct);
        var outcome = prepared.Declined;
        try
        {
            if (outcome is null)
            {
                WasmRegisterOutcome? committed = null;
                var ran = commit(() =>
                {
                    lock (_writeLock)
                        committed = Commit(prepared);
                });
                outcome = ran && committed is not null ? committed : Superseded(manifest, prepared.Descriptor.Kind);
            }
        }
        finally
        {
            Release(prepared);
        }

        if (outcome.Result is CallResult.Failed failed)
        {
            runtimeRecords.RecordOccurrence(
                manifest.PluginTypeId, new FaultSubject.Registration(manifest.PluginTypeId), failed.Version, failed.Reason);
        }

        return outcome;
    }

    private async Task<WasmPrepared> PrepareAsync(InstalledPluginManifest manifest, string? version, CancellationToken ct)
    {
        var candidates = _options.RequireSignatureWasm
            ? await SigningCandidatesAsync(manifest.PluginTypeId, ct)
            : null;
        var gate = await WasmManifestGate.EvaluateAsync(
            manifest, hostRuntime, runtime, _options.RequireSignatureWasm, logger, ct, candidates);
        if (!gate.Passed)
            return WasmPrepared.OfDecline(Decline(
                manifest, gate.Kind, gate.DeclineReason!, gate.JudgesArtifact ? version : null, gate.RepeatsOnBoot, gate.UpgradeHostCures));

        var prepared = new WasmPrepared(manifest, version, gate.WasmPath!, gate.Descriptor!, gate.Module!);
        try
        {
            if (gate.UnmetFloor is { } unmetFloor)
                AuditCompatibilityWarnedFireAndForget(manifest.PluginTypeId, unmetFloor);
            prepared.InstancelessResult = prepared.Descriptor.Kind is WasmPluginKind.Trigger or WasmPluginKind.Block
                ? TargetableTypes.InstancelessKindResult(
                    await targetable.IsTargetableAsync(manifest.PluginTypeId, logger, ct), version)
                : null;

            if (prepared.Descriptor.Kind == WasmPluginKind.Block)
                prepared.Declined = PrepareBlock(prepared);
        }
        catch
        {
            runtime.Evict(prepared.Module!);
            throw;
        }

        return prepared;
    }

    private void AuditCompatibilityWarnedFireAndForget(string pluginTypeId, Reeve.PluginPackaging.SemVer floor) =>
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                var writer = scope.ServiceProvider.GetRequiredService<Reeve.Application.Auditing.IAuditWriter>();
                await writer.WriteAsync(new Reeve.Application.Auditing.AuditEntry(
                    ActorUserId: null,
                    Action: "plugin.compatibility.warned",
                    EntityType: "PluginType",
                    Metadata: new
                    {
                        pluginTypeId,
                        reason = $"requires SDK >= {floor}; running host provides {hostRuntime.SdkVersion}",
                    }));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not audit the compatibility warning of WASM plugin '{PluginTypeId}'.", pluginTypeId);
            }
        });

    private async Task<IReadOnlyList<SigningKeyCandidate>> SigningCandidatesAsync(string pluginTypeId, CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var services = scope.ServiceProvider;
            if (services.GetService<IPluginInstallationRecords>() is not { } records
                || services.GetService<ITrustedKeysSource>() is not { } trustedKeys)
                return [];

            var installation = Reeve.Domain.Entities.PluginInstallationPrecedence.Pick(
                await records.ReadAllAsync(ct).ConfigureAwait(false), pluginTypeId);
            if (installation is null)
                return [];

            var trusted = await trustedKeys.ReadAsync(ct).ConfigureAwait(false);
            var repository = services.GetService<Reeve.Infrastructure.Persistence.ReeveDbContext>() is { } db
                ? await db.PluginRepositories.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == installation.RepositoryId, ct).ConfigureAwait(false)
                : null;
            return InstalledPluginFiles.SigningCandidatesOf(installation, repository, trusted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex,
                "Could not read the signing keys of WASM plugin '{PluginTypeId}'; under RequireSignatureWasm it is not registered.",
                pluginTypeId);
            return [];
        }
    }

    private WasmRegisterOutcome? PrepareBlock(WasmPrepared prepared)
    {
        var manifest = prepared.Manifest;
        prepared.Slot = _blockSlotByPlugin.TryGetValue(manifest.PluginTypeId, out var existing) ? existing : new WasmBlockModuleSlot();
        var registration = new WasmWorkflowBlockRegistration(
            prepared.Descriptor, runtime, prepared.Slot, PluginBlockSource.Of(manifest.PluginTypeId, manifest.Version));
        prepared.BlockFactories = registration.GetWorkflowBlockFactories();

        try
        {
            foreach (var blockFactory in prepared.BlockFactories)
                _ = BlockShape.FromPlugin(blockFactory, typeRegistry);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Declining WASM block plugin '{PluginTypeId}': {Reason}", manifest.PluginTypeId, ex.Message);
            return Decline(manifest, WasmPluginKind.Block, $"block_declaration_refused: {ex.Message}", prepared.Version, repeatsOnBoot: true);
        }

        return null;
    }

    private WasmRegisterOutcome Commit(WasmPrepared prepared)
    {
        var manifest = prepared.Manifest;
        var registered = Register(prepared);
        prepared.Kept = registered.Registered && registered.Kind == WasmPluginKind.Block;
        if (registered.Registered && !prepared.Kept && TakeBlockModule(manifest.PluginTypeId) is { } noLongerABlock)
            prepared.Displaced.Add(noLongerABlock);
        if (!registered.Registered)
        {
            return prepared.InstancelessResult is CallResult.Failed { Reason: TargetableTypes.KindChanged } kindFault
                ? registered with { Result = kindFault }
                : registered;
        }

        SweepPriorKindRegistrations(manifest.PluginTypeId, prepared.Descriptor.Kind);
        _registeredDirectoryByPlugin[manifest.PluginTypeId] = Path.GetFullPath(manifest.DirectoryPath);
        return prepared.InstancelessResult is CallResult.Failed ? registered with { Result = prepared.InstancelessResult } : registered;
    }

    private void Release(WasmPrepared prepared)
    {
        foreach (var displaced in prepared.Displaced)
            runtime.Evict(displaced);
        if (!prepared.Kept && prepared.Module is not null)
            runtime.Evict(prepared.Module);
    }

    private static WasmRegisterOutcome Superseded(InstalledPluginManifest manifest, WasmPluginKind kind) =>
        new(false, kind, manifest.PluginTypeId, "superseded") { Result = new CallResult.Cancelled() };

    private IWasmModule? TakeBlockModule(string pluginTypeId) =>
        _blockSlotByPlugin.TryRemove(pluginTypeId, out var slot) ? slot.Take() : null;

    private WasmRegisterOutcome Register(WasmPrepared prepared)
    {
        var (manifest, wasmPath, descriptor, version) = (prepared.Manifest, prepared.WasmPath, prepared.Descriptor, prepared.Version);
        switch (descriptor.Kind)
        {
            case WasmPluginKind.NotificationSink:
            case WasmPluginKind.HttpEndpoint:
                return RegisterFactory(manifest, wasmPath, descriptor, version);

            case WasmPluginKind.MqttSubscriber:
            case WasmPluginKind.DeviceDriver:
                logger.LogWarning(
                    "WASM plugin '{PluginTypeId}' from '{Module}' declares the kind {Kind}, which the host no longer runs; refusing to load it. A plugin that talks to an MQTT broker is a native plugin with its own client.",
                    manifest.PluginTypeId, wasmPath, descriptor.Kind);
                return Decline(manifest, descriptor.Kind, "removed_kind", version, repeatsOnBoot: true);

            case WasmPluginKind.Trigger:
                return RegisterTrigger(manifest, wasmPath, descriptor, version);

            case WasmPluginKind.Block:
                return RegisterBlock(prepared);

            default:
                logger.LogWarning(
                    "WASM plugin '{PluginTypeId}' from '{Module}' declares an unrecognized kind; refusing to load it.",
                    manifest.PluginTypeId, wasmPath);
                return Decline(manifest, WasmPluginKind.Unknown, "unrecognized_kind", version, repeatsOnBoot: true);
        }
    }

    private void SweepPriorKindRegistrations(string pluginTypeId, WasmPluginKind incomingKind)
    {
        var incomingIsFactory =
            incomingKind is WasmPluginKind.NotificationSink or WasmPluginKind.HttpEndpoint;

        if (!incomingIsFactory && pluginRegistry.Find(pluginTypeId) is WasmPluginFactoryProxy)
        {
            pluginRegistry.Unregister(pluginTypeId);
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogKindChangeRemovedFactoryLane(logger, loggedPluginTypeId);
            }
        }

        if (incomingKind is not WasmPluginKind.Trigger
            && triggerPluginRegistry.Find(pluginTypeId) is WasmTriggerPluginFactory)
        {
            triggerPluginRegistry.Unregister(pluginTypeId);
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogKindChangeRemovedTriggerLane(logger, loggedPluginTypeId);
            }
        }

        if (incomingKind is not WasmPluginKind.Block && _blockIdsByPlugin.TryRemove(pluginTypeId, out var priorBlockIds))
        {
            workflowBlockRegistry.RemoveOwnedBlocks(pluginTypeId, priorBlockIds);
            if (logger.IsEnabled(LogLevel.Information))
            {
                var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
                LogKindChangeRemovedBlockLane(logger, loggedPluginTypeId);
            }
        }
    }

    private WasmRegisterOutcome RegisterFactory(
        InstalledPluginManifest manifest, string wasmPath, WasmPluginDescriptor descriptor, string? version)
    {
        var factory = new WasmPluginFactoryProxy(
            manifest.PluginTypeId, wasmPath, descriptor, manifest.Permissions, runtime);

        var incumbent = pluginRegistry.Find(manifest.PluginTypeId);
        if (incumbent is not null && incumbent is not WasmPluginFactoryProxy)
        {
            logger.LogWarning(
                "Refusing to hot-register WASM plugin '{PluginTypeId}': a non-WASM (native/built-in) factory with that id is already registered; not shadowing it.",
                manifest.PluginTypeId);
            return Decline(manifest, descriptor.Kind, IdHeldByNonWasmFactoryCode, version: null, repeatsOnBoot: false);
        }

        if (!pluginRegistry.TryRegister(factory, PluginFactoryOrigin.HotWasm, version))
        {
            logger.LogWarning(
                "WASM plugin '{PluginTypeId}' could not be registered (id is held by a non-WASM factory); skipping.",
                manifest.PluginTypeId);
            return Decline(manifest, descriptor.Kind, IdHeldByNonWasmFactoryCode, version: null, repeatsOnBoot: false);
        }

        pluginRegistry.ClearInstanceless(manifest.PluginTypeId);

        LogRegisteredWasmPlugin(logger, descriptor.Kind, manifest.PluginTypeId, wasmPath);
        return new WasmRegisterOutcome(true, descriptor.Kind, manifest.PluginTypeId, null)
        {
            Result = new CallResult.Ok(version),
        };
    }

    private WasmRegisterOutcome RegisterTrigger(
        InstalledPluginManifest manifest, string wasmPath, WasmPluginDescriptor descriptor, string? version)
    {
        var factory = new WasmTriggerPluginFactory(
            manifest.PluginTypeId, wasmPath, descriptor, runtime, loggerFactory,
            manifest.Permissions, scopeFactory);

        var incumbent = triggerPluginRegistry.Find(manifest.PluginTypeId);
        if (incumbent is not null && incumbent is not WasmTriggerPluginFactory)
        {
            logger.LogWarning(
                "Refusing to hot-register WASM trigger '{PluginTypeId}': a non-WASM (native/built-in) trigger with that id is already registered; not shadowing it.",
                manifest.PluginTypeId);
            return Decline(manifest, WasmPluginKind.Trigger, IdHeldByNonWasmFactoryCode, version: null, repeatsOnBoot: false);
        }

        triggerPluginRegistry.Register(factory);

        pluginRegistry.MarkInstanceless(manifest.PluginTypeId, version);

        LogRegisteredWasmTriggerPlugin(logger, manifest.PluginTypeId, wasmPath);
        return new WasmRegisterOutcome(true, WasmPluginKind.Trigger, manifest.PluginTypeId, null)
        {
            Result = new CallResult.Ok(version),
        };
    }

    private WasmRegisterOutcome RegisterBlock(WasmPrepared prepared)
    {
        var (manifest, wasmPath, descriptor, version) = (prepared.Manifest, prepared.WasmPath, prepared.Descriptor, prepared.Version);
        var blockFactories = prepared.BlockFactories!;

        foreach (var blockFactory in blockFactories)
        {
            var incumbent = workflowBlockRegistry.Find(blockFactory.BlockTypeId);
            if (incumbent is not null && incumbent is not WasmWorkflowBlockFactory)
            {
                logger.LogWarning(
                    "Refusing to hot-register WASM block '{BlockTypeId}' (plugin '{PluginTypeId}'): a non-WASM (native/built-in) block with that id is already registered; not shadowing it.",
                    blockFactory.BlockTypeId, manifest.PluginTypeId);
                return Decline(manifest, WasmPluginKind.Block, IdHeldByNonWasmFactoryCode, version: null, repeatsOnBoot: false);
            }

            if (incumbent is not null && workflowBlockRegistry.OwnerOf(blockFactory.BlockTypeId) is { } holder
                && !string.Equals(holder, manifest.PluginTypeId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Refusing to hot-register WASM block '{BlockTypeId}' (plugin '{PluginTypeId}'): WASM plugin '{Holder}' already registered a block with that id; not taking it over.",
                    blockFactory.BlockTypeId, manifest.PluginTypeId, holder);
                return Decline(manifest, WasmPluginKind.Block, "block_id_held_by_another_plugin", version: null, repeatsOnBoot: false);
            }
        }

        if (_blockSlotByPlugin.TryGetValue(manifest.PluginTypeId, out var heldSlot) && !ReferenceEquals(heldSlot, prepared.Slot)
            && heldSlot.Take() is { } strandedModule)
            prepared.Displaced.Add(strandedModule);
        _blockSlotByPlugin[manifest.PluginTypeId] = prepared.Slot!;

        var replacedModule = prepared.Slot!.Swap(prepared.Module!);
        var replaced = workflowBlockRegistry.ReplaceOwnedBlocks(manifest.PluginTypeId, blockFactories);

        if (replacedModule is not null)
            prepared.Displaced.Add(replacedModule);

        _blockIdsByPlugin[manifest.PluginTypeId] = replaced.Held;

        foreach (var droppedId in replaced.Removed)
        {
            LogDroppedWasmBlockUnregistered(logger, droppedId, manifest.PluginTypeId);
        }

        pluginRegistry.MarkInstanceless(manifest.PluginTypeId, version);

        LogRegisteredWasmBlockPlugin(logger, manifest.PluginTypeId, wasmPath, descriptor.WorkflowBlocks.Count);
        return new WasmRegisterOutcome(true, WasmPluginKind.Block, manifest.PluginTypeId, null)
        {
            Result = new CallResult.Ok(version),
        };
    }

    public IReadOnlySet<string>? GetRegisteredBlockIds(string pluginTypeId) =>
        _blockIdsByPlugin.TryGetValue(pluginTypeId, out var ids) ? ids : null;

    public void ForgetRegisteredBlockIds(string pluginTypeId)
    {
        IWasmModule? module;
        lock (_writeLock)
            module = Forget(pluginTypeId);
        if (module is not null)
            runtime.Evict(module);
    }

    private IWasmModule? Forget(string pluginTypeId)
    {
        var module = TakeBlockModule(pluginTypeId);
        _blockIdsByPlugin.TryRemove(pluginTypeId, out _);
        _registeredDirectoryByPlugin.TryRemove(pluginTypeId, out _);
        return module;
    }

    public bool EvictType(string pluginTypeId)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeId))
            return false;

        var evicted = false;
        IWasmModule? module;
        lock (_writeLock)
        {
            if (pluginRegistry.Find(pluginTypeId) is WasmPluginFactoryProxy)
                evicted |= pluginRegistry.Unregister(pluginTypeId);

            if (triggerPluginRegistry.Find(pluginTypeId) is WasmTriggerPluginFactory)
                evicted |= triggerPluginRegistry.Unregister(pluginTypeId);

            if (GetRegisteredBlockIds(pluginTypeId) is { } trackedBlockIds)
                evicted |= workflowBlockRegistry.RemoveOwnedBlocks(pluginTypeId, trackedBlockIds).Count > 0;

            module = Forget(pluginTypeId);

            pluginRegistry.ClearInstanceless(pluginTypeId);
        }

        if (module is not null)
            runtime.Evict(module);

        if (evicted && logger.IsEnabled(LogLevel.Information))
        {
            var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
            LogWasmTypeEvicted(logger, loggedPluginTypeId);
        }

        return evicted;
    }

    public bool IsRegisteredFromDirectory(string pluginTypeId, string directory) =>
        _registeredDirectoryByPlugin.TryGetValue(pluginTypeId, out var loadedDirectory)
        && string.Equals(Path.GetFullPath(directory), loadedDirectory,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static WasmRegisterOutcome Decline(
        InstalledPluginManifest manifest, WasmPluginKind kind, string reason, string? version, bool repeatsOnBoot,
        bool upgradeHostCures = false) =>
        new(false, kind, manifest.PluginTypeId, reason)
        {
            Result = new CallResult.Failed(reason, version) { RepeatsOnBoot = repeatsOnBoot, UpgradeHostCures = upgradeHostCures },
            UpgradeHostCures = upgradeHostCures,
        };

    [LoggerMessage(Level = LogLevel.Information, Message = "Kind change for WASM plugin '{PluginTypeId}': removed its stale factory-lane registration after registering the new kind.")]
    private static partial void LogKindChangeRemovedFactoryLane(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Kind change for WASM plugin '{PluginTypeId}': removed its stale trigger-lane registration after registering the new kind.")]
    private static partial void LogKindChangeRemovedTriggerLane(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Kind change for WASM plugin '{PluginTypeId}': removed its stale block-lane registration(s) after registering the new kind.")]
    private static partial void LogKindChangeRemovedBlockLane(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered WASM {Kind} plugin '{PluginTypeId}' from '{Module}'.")]
    private static partial void LogRegisteredWasmPlugin(ILogger logger, WasmPluginKind kind, string pluginTypeId, string module);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered WASM trigger plugin '{PluginTypeId}' from '{Module}'.")]
    private static partial void LogRegisteredWasmTriggerPlugin(ILogger logger, string pluginTypeId, string module);

    [LoggerMessage(Level = LogLevel.Information, Message = "Unregistered dropped WASM block '{BlockTypeId}' from plugin '{PluginTypeId}' on update (no longer exported).")]
    private static partial void LogDroppedWasmBlockUnregistered(ILogger logger, string blockTypeId, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered WASM block plugin '{PluginTypeId}' from '{Module}' ({BlockCount} block(s)).")]
    private static partial void LogRegisteredWasmBlockPlugin(ILogger logger, string pluginTypeId, string module, int blockCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "WASM eviction: unregistered uninstalled plugin type '{PluginTypeId}' from the live registries.")]
    private static partial void LogWasmTypeEvicted(ILogger logger, string pluginTypeId);
}

internal sealed class WasmPrepared
{
    public WasmPrepared(InstalledPluginManifest manifest, string? version, string wasmPath, WasmPluginDescriptor descriptor, IWasmModule module)
    {
        Manifest = manifest;
        Version = version;
        WasmPath = wasmPath;
        Descriptor = descriptor;
        Module = module;
    }

    private WasmPrepared(WasmRegisterOutcome declined)
    {
        Declined = declined;
        Manifest = null!;
        WasmPath = string.Empty;
        Descriptor = null!;
    }

    public static WasmPrepared OfDecline(WasmRegisterOutcome declined) => new(declined);

    public InstalledPluginManifest Manifest { get; }
    public string? Version { get; }
    public string WasmPath { get; }
    public WasmPluginDescriptor Descriptor { get; }
    public IWasmModule? Module { get; }
    public CallResult? InstancelessResult { get; set; }
    public WasmBlockModuleSlot? Slot { get; set; }
    public IReadOnlyCollection<IWorkflowBlockFactory>? BlockFactories { get; set; }
    public WasmRegisterOutcome? Declined { get; set; }

    public bool Kept { get; set; }

    public List<IWasmModule> Displaced { get; } = [];
}

public sealed record WasmRegisterOutcome(bool Registered, WasmPluginKind Kind, string PluginTypeId, string? DeclineReason)
{
    public bool UpgradeHostCures { get; init; }

    public CallResult Result { get; init; } = new CallResult.NotApplicable();

    public ActivationCall Call => new(CallKind.Registration, new FaultSubject.Registration(PluginTypeId), Result);
}
