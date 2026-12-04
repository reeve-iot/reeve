using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public sealed class NativeAlertSubscriberSwap
{
    private readonly IReadOnlyList<PluginAlertSubscriberType> _types;
    private readonly BootOnlyPartKinds _declared;
    private readonly IAlertSubscriberSlots _slots;
    private readonly NativeBootLedger _ledger;
    private readonly PluginRuntimeRecords _records;
    private readonly ILogger _logger;
    private readonly string? _refusal;

    private NativeAlertSubscriberSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<PluginAlertSubscriberType> types,
        BootOnlyPartKinds declared,
        IAlertSubscriberSlots slots,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        string? refusal = null)
    {
        _refusal = refusal;
        PluginTypeId = pluginTypeId;
        Version = version;
        _types = types;
        _declared = declared;
        _slots = slots;
        _ledger = ledger;
        _records = records;
        _logger = logger;
    }

    public string PluginTypeId { get; }

    public string? Version { get; }

    internal static NativeAlertSubscriberSwap? Prepare(
        string pluginTypeId,
        string? version,
        PluginLoader.NativeFactoryLoadResult load,
        IAlertSubscriberSlots slots,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger) =>
        load.AlertSubscribers.Count == 0 && !slots.HoldsSlotsOf(pluginTypeId)
            ? null
            : new NativeAlertSubscriberSwap(
                pluginTypeId, version, load.AlertSubscribers, load.BootOnlyParts, slots, ledger, records, logger);

    internal static NativeAlertSubscriberSwap? PreparePooled(
        string pluginTypeId,
        string? version,
        IReadOnlyList<PluginAlertSubscriberType> entries,
        BootOnlyPartKinds declared,
        IAlertSubscriberSlots slots,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        string? refusal = null) =>
        entries.Count == 0 && !slots.HoldsSlotsOf(pluginTypeId)
            ? null
            : new NativeAlertSubscriberSwap(pluginTypeId, version, entries, declared, slots, ledger, records, logger, refusal);

    internal async Task<AlertSubscriberSwapOutcome?> CompleteAsync(
        IReadOnlyList<ActivationCall> calls, string? hostFailure, RegistryCommit commit, CancellationToken cancellationToken)
    {
        if (ActivationShortfall.Of(calls, hostFailure, Version) is { } shortfall)
            return Record(AlertSubscriberSwapOutcome.NotSwapped(Version, shortfall));

        AlertSubscriberReplacement replacement;
        try
        {
            replacement = await _slots.ReplaceOwnedAsync(PluginTypeId, _types, commit, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Record(AlertSubscriberSwapOutcome.NotSwapped(Version, "the activation was cancelled while they were built"));
        }

        switch (replacement.Result)
        {
            case AlertSubscriberReplacementResult.Superseded:
                _logger.LogInformation(
                    "Native hot-install: the alert subscriber swap of '{PluginTypeId}' {Version} was superseded by a newer install; its subscribers stay as they are.",
                    PluginTypeId, Version);
                return null;
            case AlertSubscriberReplacementResult.Failed:
                return Record(AlertSubscriberSwapOutcome.AfterRestart(Version, replacement.Reason ?? "they could not be built"));
        }

        if (_types.Count == 0)
            _ledger.RecordPartsUnloaded(PluginTypeId, BootOnlyPartKinds.AlertSubscribers);
        else
            _ledger.RecordPartsLoaded(PluginTypeId, BootOnlyPartKinds.AlertSubscribers, Version);
        return Record(_refusal is { } refusal
            ? AlertSubscriberSwapOutcome.NotSwapped(Version, refusal)
            : AlertSubscriberSwapOutcome.Live(Version));
    }

    internal BootOnlyPartsVerdict Verdict() =>
        BootOnlyPartsFunction.Decide(_declared, _ledger.BootOnlyPartsOf(PluginTypeId), Version);

    private AlertSubscriberSwapOutcome Record(AlertSubscriberSwapOutcome outcome)
    {
        _records.RecordAlertSubscribers(PluginTypeId, outcome);
        _logger.Log(
            outcome.Swapped ? LogLevel.Information : LogLevel.Warning,
            "Native hot-install: '{PluginTypeId}' {Version} on this replica: {AlertSubscribersOutcome}.",
            PluginTypeId, Version, outcome.Describe());
        return outcome;
    }
}
