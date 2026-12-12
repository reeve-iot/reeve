using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public sealed record NativeRegisterOutcome(bool Registered, string PluginTypeId, string? DeclineReason)
{
    public bool UpgradeHostCures { get; init; }

    public CallResult Result { get; init; } = new CallResult.NotApplicable();

    public ActivationCall Call => new(CallKind.Registration, new FaultSubject.Registration(PluginTypeId), Result);

    public bool Instanceless { get; init; }

    public NativeBlockSwap? Blocks { get; init; }

    public BlockSwapOutcome? BlocksOutcome { get; init; }

    public NativeAlertSubscriberSwap? AlertSubscribers { get; init; }

    public AlertSubscriberSwapOutcome? AlertSubscribersOutcome { get; init; }

    internal Pools.Pooled.PooledTriggerSwap? Triggers { get; init; }

    internal Func<RegistryCommit, RegistryCommit>? MakesOwnerCurrent { get; init; }

    public bool SwapsParts => Blocks is not null || AlertSubscribers is not null || Triggers is not null;

    public async Task<NativeRegisterOutcome> AfterInstanceCallsAsync(
        IReadOnlyList<ActivationCall> calls, RegistryCommit commit, string? hostFailure = null,
        CancellationToken cancellationToken = default)
    {
        if (!SwapsParts)
            return this;

        commit = MakesOwnerCurrent?.Invoke(commit) ?? commit;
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

        var swapped = (Blocks is null || blocks is { Swapped: true })
            && (AlertSubscribers is null || alertSubscribers is { Swapped: true })
            && (Triggers is null || triggersWritten is true);
        return completed with
        {
            Result = Instanceless && swapped ? new CallResult.Ok(Blocks?.Version ?? AlertSubscribers?.Version ?? Triggers!.Version) : Result,
        };
    }
}

public interface INativePluginTypeRegistrar
{
    Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(string installDir, string? version, CancellationToken cancellationToken);

    Task<NativeRegisterOutcome> RegisterFromDirectoryAsync(
        string installDir, string? version, RegistryCommit commit, CancellationToken cancellationToken);
}

internal sealed partial class NativeRegistrar(
    NativePluginCatalogue catalogue,
    PooledPluginFactories pooledFactories,
    PluginRegistry pluginRegistry,
    ILogger<NativeRegistrar> logger,
    ITargetableTypes targetable,
    PluginRuntimeRecords runtimeRecords,
    NativeBootLedger bootLedger,
    Reeve.Infrastructure.Automations.WorkflowBlockRegistry blockRegistry,
    Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots alertSubscribers,
    Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar pooledParts,
    Reeve.Infrastructure.Plugins.Pools.Pooled.IPooledTypeVerification verification,
    NativeBlockRetirements? blockRetirements = null) : INativePluginTypeRegistrar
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

    private NativeRegisterOutcome DeclinedByRefusal(InstalledPluginManifest manifest, NativeEntryReading.Refused refused, string? version) =>
        Declined(
            manifest.PluginTypeId, refused.Refusal.Code,
            refused.Refusal.Code == NativePluginRefusals.EntryDllMissing ? null : version, repeatsOnBoot: true,
            occurrence: NativePluginRefusals.Occurrence(refused.Refusal.Code, refused.Refusal.Problem),
            upgradeHostCures: refused.Refusal.UpgradeHostCures);

    internal Task<NativeRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, CancellationToken cancellationToken) =>
        RegisterOrReplaceAsync(manifest, version, RegistryCommits.Immediate, cancellationToken);

    internal async Task<NativeRegisterOutcome> RegisterOrReplaceAsync(
        InstalledPluginManifest manifest, string? version, RegistryCommit commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(commit);
        blockRetirements?.End(manifest.PluginTypeId);

        if (PluginReleaseManifest.IsReservedPluginTypeId(manifest.PluginTypeId))
        {
            logger.LogError(
                "Native registration REFUSED for the install in '{Directory}': pluginTypeId '{PluginTypeId}' is a "
                + "reserved (an api/plugins route segment or the platform's own plugin type id). Nothing from that "
                + "directory is registered; rename the plugin type and re-install it.",
                manifest.DirectoryPath, manifest.PluginTypeId);
            return Declined(manifest.PluginTypeId, "reserved_plugin_type_id", version: null, repeatsOnBoot: true);
        }

        if (manifest.LoaderKind != Reeve.PluginAbstractions.PluginLoaderKind.Native)
            return Declined(manifest.PluginTypeId, "not_native", version, repeatsOnBoot: true);

        var reading = catalogue.Read(manifest);
        if (reading is NativeEntryReading.Refused refused)
        {
            return DeclinedByRefusal(manifest, refused, version);
        }

        var entry = ((NativeEntryReading.Found)reading).Entry;
        if (catalogue.VerifyForRegistration(manifest, entry) is { } rejection)
        {
            return DeclinedByCatalogue(manifest.PluginTypeId, rejection, version);
        }

        if (entry.Declared.Factory is not { } descriptor)
        {
            var kind = TargetableTypes.InstancelessKindResult(
                await targetable.IsTargetableAsync(manifest.PluginTypeId, logger, cancellationToken).ConfigureAwait(false),
                version);
            if (kind is CallResult.Failed failed)
            {
                return Declined(manifest.PluginTypeId, failed.Reason, failed.Version, failed.RepeatsOnBoot);
            }

            if (!commit(() =>
                {
                    verification.Forget(manifest.PluginTypeId);
                    pluginRegistry.MarkInstanceless(manifest.PluginTypeId, version);
                }))
                return Superseded(manifest.PluginTypeId);

            var prepared = PrepareParts(entry, version);
            return new NativeRegisterOutcome(false, manifest.PluginTypeId, "no_plugin_factory")
            {
                Instanceless = true,
                Blocks = prepared.Parts.Blocks,
                Triggers = prepared.Parts.Triggers,
                AlertSubscribers = prepared.Parts.AlertSubscribers,
                MakesOwnerCurrent = prepared.MakesOwnerCurrent,
            };
        }

        var factory = pooledFactories.Create(entry);
        var registered = false;
        if (!commit(() =>
            {
                verification.Forget(manifest.PluginTypeId);
                registered = pluginRegistry.TryRegister(
                    factory, PluginFactoryOrigin.HotNativeInstall, version,
                    DiscoveryMatcher.From(entry.PluginTypeId, descriptor.DiscoveryMatchers));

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

        LogHotRegisteredNativePluginType(
            logger,
            manifest.PluginTypeId,
            factory.DisplayName,
            manifest.Version ?? "?",
            manifest.DirectoryPath);
        var preparedParts = PrepareParts(entry, version);
        return new NativeRegisterOutcome(true, manifest.PluginTypeId, null)
        {
            Result = new CallResult.Ok(version),
            Blocks = preparedParts.Parts.Blocks,
            Triggers = preparedParts.Parts.Triggers,
            AlertSubscribers = preparedParts.Parts.AlertSubscribers,
            MakesOwnerCurrent = preparedParts.MakesOwnerCurrent,
        };
    }

    private (PreparedPooledParts Parts, Func<RegistryCommit, RegistryCommit>? MakesOwnerCurrent) PrepareParts(
        NativePluginEntry entry, string? version)
    {
        var pluginTypeId = entry.PluginTypeId;
        var registrar = pooledParts;
        var parts = entry.Declared.Parts;
        if (parts.Blocks.Count + parts.Triggers.Count + parts.AlertSubscribers.Count == 0)
        {
            return (
                new(
                    NativeBlockSwap.Prepare(pluginTypeId, version, [], [], blockRegistry, bootLedger, runtimeRecords, logger),
                    registrar.PrepareTriggerRemoval(pluginTypeId, version),
                    NativeAlertSubscriberSwap.Prepare(pluginTypeId, version, [], alertSubscribers, bootLedger, runtimeRecords, logger)),
                commit => registrar.CommitForgetting(pluginTypeId, commit));
        }

        var owner = new PooledPartsOwner(pluginTypeId, Path.GetFullPath(entry.AssemblyPath), version, entry.RequestedFallback, entry.Declared);
        return (registrar.Prepare(owner, version), commit => registrar.CommitMakingCurrent(owner, commit));
    }

    private static NativeRegisterOutcome Superseded(string pluginTypeId) =>
        new(false, pluginTypeId, "superseded") { Result = new CallResult.Cancelled() };

    private NativeRegisterOutcome DeclinedByCatalogue(string pluginTypeId, NativePluginRefusal rejection, string? version)
    {
        var result = CallResult.Failed.Refusal(rejection.Code, version, rejection.RepeatsOnBoot, rejection.UpgradeHostCures);
        runtimeRecords.RecordOccurrence(
            pluginTypeId, new FaultSubject.Registration(pluginTypeId), result.Version,
            NativePluginRefusals.Occurrence(rejection.Code, rejection.Problem));
        return new NativeRegisterOutcome(false, pluginTypeId, rejection.Code)
        {
            Result = result,
            UpgradeHostCures = rejection.UpgradeHostCures,
        };
    }

    private NativeRegisterOutcome Declined(
        string pluginTypeId, string reason, string? version, bool repeatsOnBoot, string? occurrence = null, bool upgradeHostCures = false)
    {
        runtimeRecords.RecordOccurrence(pluginTypeId, new FaultSubject.Registration(pluginTypeId), version, occurrence ?? reason);
        return new NativeRegisterOutcome(false, pluginTypeId, reason)
        {
            Result = new CallResult.Failed(reason, version) { RepeatsOnBoot = repeatsOnBoot, UpgradeHostCures = upgradeHostCures },
            UpgradeHostCures = upgradeHostCures,
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Hot-registered native plugin type '{PluginTypeId}' ({DisplayName}) version {Version} from '{Directory}'; the pool has not verified it yet.")]
    private static partial void LogHotRegisteredNativePluginType(ILogger logger, string pluginTypeId, string displayName, string version, string directory);
}
