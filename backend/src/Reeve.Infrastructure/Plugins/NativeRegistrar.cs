using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public sealed record NativeRegisterOutcome(bool Registered, string PluginTypeId, string? DeclineReason)
{
    public CallResult Result { get; init; } = new CallResult.NotApplicable();

    public bool BootOnlyPartsPending { get; init; }

    public BootOnlyPartKinds PendingBootOnlyPartKinds { get; init; }

    public ActivationCall Call => new(CallKind.Registration, new FaultSubject.Registration(PluginTypeId), Result);

    public bool Instanceless { get; init; }

    public NativeBlockSwap? Blocks { get; init; }

    public BlockSwapOutcome? BlocksOutcome { get; init; }

    public NativeAlertSubscriberSwap? AlertSubscribers { get; init; }

    public AlertSubscriberSwapOutcome? AlertSubscribersOutcome { get; init; }

    internal Pools.Pooled.PooledTriggerSwap? Triggers { get; init; }

    public bool SwapsParts => Blocks is not null || AlertSubscribers is not null || Triggers is not null;

    public async Task<NativeRegisterOutcome> AfterInstanceCallsAsync(
        IReadOnlyList<ActivationCall> calls, RegistryCommit commit, string? hostFailure = null,
        CancellationToken cancellationToken = default)
    {
        if (!SwapsParts)
            return this;

        var blocks = Blocks?.Complete(calls, hostFailure, commit);
        var alertSubscribers = AlertSubscribers is { } subscriberSwap
            ? await subscriberSwap.CompleteAsync(calls, hostFailure, commit, cancellationToken).ConfigureAwait(false)
            : null;
        var triggersWritten = Triggers?.Complete(calls, hostFailure, commit);
        var completed = this with
        {
            Blocks = null,
            AlertSubscribers = null,
            Triggers = null,
            BlocksOutcome = blocks,
            AlertSubscribersOutcome = alertSubscribers,
        };
        if (blocks is null && alertSubscribers is null && triggersWritten is not true)
            return completed;

        var verdict = Blocks?.Verdict() ?? AlertSubscribers?.Verdict() ?? default;
        var swapped = (Blocks is null || blocks is { Swapped: true })
            && (AlertSubscribers is null || alertSubscribers is { Swapped: true })
            && (Triggers is null || triggersWritten is true);
        return completed with
        {
            Result = Instanceless && swapped ? new CallResult.Ok(Blocks?.Version ?? AlertSubscribers?.Version ?? Triggers!.Version) : Result,
            BootOnlyPartsPending = verdict.Pending,
            PendingBootOnlyPartKinds = verdict.NamedKinds,
        };
    }
}

public interface INativePluginTypeRegistrar
{
    Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(string installDir, string? version, CancellationToken cancellationToken);

    Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(
        string installDir, string? version, RegistryCommit commit, CancellationToken cancellationToken);
}

internal sealed class NativeRegistrar(
    PluginLoader loader,
    PluginRegistry pluginRegistry,
    ILogger<NativeRegistrar> logger,
    ITargetableTypes targetable,
    PluginRuntimeRecords runtimeRecords,
    NativeBootLedger bootLedger,
    Reeve.Infrastructure.Automations.WorkflowBlockRegistry blockRegistry,
    Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots alertSubscribers,
    NativeBlockRetirements? blockRetirements = null,
    Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar? pooledParts = null) : INativePluginTypeRegistrar
{
    public Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(string installDir, string? version, CancellationToken cancellationToken) =>
        RegisterFromDirectoryAsync(installDir, version, RegistryCommits.Immediate, cancellationToken);

    public async Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(
        string installDir, string? version, RegistryCommit commit, CancellationToken cancellationToken)
    {
        var manifest = InstalledPluginManifest.TryRead(installDir);
        if (manifest is null)
        {
            logger.LogWarning(
                "Native hot-registration: on-disk manifest missing or invalid at '{Dir}'; the type will only become visible after a restart.",
                installDir);
            return new NativeRegisterOutcome(false, string.Empty, "manifest_missing")
            {
                Result = new CallResult.Failed("manifest_missing", null),
            };
        }

        return await RegisterOrReplaceAsync(manifest, version, commit, cancellationToken).ConfigureAwait(false);
    }

    internal Task<NativeRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, CancellationToken cancellationToken) =>
        RegisterOrReplaceAsync(manifest, version, RegistryCommits.Immediate, cancellationToken);

    internal async Task<NativeRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, RegistryCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(commit);
        blockRetirements?.End(manifest.PluginTypeId);

        if (PluginRepositoryService.IsReservedPluginTypeId(manifest.PluginTypeId))
        {
            logger.LogError(
                "Native registration REFUSED for the install in '{Directory}': pluginTypeId '{PluginTypeId}' is a "
                + "reserved (an api/plugins route segment or the platform's own plugin type id). Nothing from that "
                + "directory is registered; rename the plugin type and re-install it.",
                manifest.DirectoryPath, manifest.PluginTypeId);
            return Declined(manifest.PluginTypeId, "reserved_plugin_type_id", version: null, repeatsOnBoot: true);
        }

        var load = loader.LoadInstalledNativeFactory(manifest);

        if (load.PartialLoad is { } partialLoad)
        {
            runtimeRecords.RecordOccurrence(manifest.PluginTypeId, new FaultSubject.Registration(manifest.PluginTypeId), version, partialLoad);
        }

        var factory = load.Factory;
        if (factory is null)
        {
            var reason = load.DeclineReason ?? "gate_declined";
            if (reason == "no_plugin_factory")
            {
                var kind = TargetableTypes.InstancelessKindResult(
                    await targetable.IsTargetableAsync(manifest.PluginTypeId, logger, cancellationToken).ConfigureAwait(false),
                    version);
                if (kind is CallResult.Failed failed)
                {
                    return Declined(manifest.PluginTypeId, failed.Reason, failed.Version, failed.RepeatsOnBoot);
                }

                if (!commit(() => pluginRegistry.MarkInstanceless(manifest.PluginTypeId, version)))
                    return Superseded(manifest.PluginTypeId);

                var prepared = await PreparePartsAsync(manifest.PluginTypeId, version, load, cancellationToken).ConfigureAwait(false);
                return new NativeRegisterOutcome(false, manifest.PluginTypeId, reason)
                {
                    Instanceless = true,
                    Blocks = prepared.Blocks,
                    Triggers = prepared.Triggers,
                    AlertSubscribers = prepared.AlertSubscribers,
                };
            }

            return Declined(manifest.PluginTypeId, reason, load.JudgesArtifact ? version : null, load.RepeatsOnBoot);
        }

        var registered = false;
        if (!commit(() =>
            {
                registered = pluginRegistry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, version, load.Matchers);

                if (registered)
                    pluginRegistry.ClearInstanceless(manifest.PluginTypeId);
            }))
        {
            return Superseded(manifest.PluginTypeId);
        }

        if (!registered)
        {
            logger.LogWarning(
                "Native hot-registration: the registry refused plugin type '{PluginTypeId}'; it will only become visible after a restart.",
                manifest.PluginTypeId);
            return Declined(manifest.PluginTypeId, "registry_refused", version: null, repeatsOnBoot: false);
        }

        logger.LogInformation(
            "Hot-registered native plugin type '{PluginTypeId}' ({DisplayName}) version {Version} from '{Directory}'; it is usable without a restart.",
            manifest.PluginTypeId, factory.DisplayName, manifest.Version ?? "?", manifest.DirectoryPath);
        var bootOnlyParts = BootOnlyPartsFunction.Decide(load.BootOnlyParts, bootLedger.BootOnlyPartsOf(manifest.PluginTypeId), version);
        var preparedParts = await PreparePartsAsync(manifest.PluginTypeId, version, load, cancellationToken).ConfigureAwait(false);
        return new NativeRegisterOutcome(true, manifest.PluginTypeId, null)
        {
            Result = new CallResult.Ok(version),
            BootOnlyPartsPending = bootOnlyParts.Pending,
            PendingBootOnlyPartKinds = bootOnlyParts.NamedKinds,
            Blocks = preparedParts.Blocks,
            Triggers = preparedParts.Triggers,
            AlertSubscribers = preparedParts.AlertSubscribers,
        };
    }

    private async Task<Reeve.Infrastructure.Plugins.Pools.Pooled.PreparedPooledParts> PreparePartsAsync(
        string pluginTypeId, string? version, PluginLoader.NativeFactoryLoadResult load, CancellationToken cancellationToken)
    {
        if (load.PooledOwner is not { } pooledOwner)
        {
            return new(NativeBlockSwap.Prepare(pluginTypeId, version, load, blockRegistry, bootLedger, runtimeRecords, logger), null, PrepareAlertSubscribers(pluginTypeId, version, load));
        }

        var registrar = pooledParts ?? throw new InvalidOperationException("The pooled parts of a plugin type need the pooled parts registrar.");
        if (!load.DeclaresPooledParts)
        {
            registrar.Forget(pluginTypeId);
            return new(
                NativeBlockSwap.PreparePooled(pluginTypeId, version, [], [], load.BootOnlyParts, blockRegistry, bootLedger, runtimeRecords, logger),
                registrar.PrepareTriggerRemoval(pluginTypeId, version),
                NativeAlertSubscriberSwap.PreparePooled(pluginTypeId, version, [], load.BootOnlyParts, alertSubscribers, bootLedger, runtimeRecords, logger));
        }

        return await registrar.PrepareAsync(pooledOwner with { Version = version }, version, load.BootOnlyParts, cancellationToken).ConfigureAwait(false);
    }

    private NativeAlertSubscriberSwap? PrepareAlertSubscribers(
        string pluginTypeId, string? version, PluginLoader.NativeFactoryLoadResult load) =>
        NativeAlertSubscriberSwap.Prepare(pluginTypeId, version, load, alertSubscribers, bootLedger, runtimeRecords, logger);

    private static NativeRegisterOutcome Superseded(string pluginTypeId) =>
        new(false, pluginTypeId, "superseded") { Result = new CallResult.Cancelled() };

    private NativeRegisterOutcome Declined(string pluginTypeId, string reason, string? version, bool repeatsOnBoot)
    {
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Registration(pluginTypeId), version, reason);
        return new NativeRegisterOutcome(false, pluginTypeId, reason)
        {
            Result = new CallResult.Failed(reason, version) { RepeatsOnBoot = repeatsOnBoot },
        };
    }
}
