using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class NativeAlertSubscriberSwap
{
    private readonly IReadOnlyList<PluginAlertSubscriberType> _types;
    private readonly IAlertSubscriberSlots _slots;
    private readonly NativeBootLedger _ledger;
    private readonly PluginRuntimeRecords _records;
    private readonly ILogger _logger;
    private readonly string? _refusal;

    private NativeAlertSubscriberSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<PluginAlertSubscriberType> types,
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
        IReadOnlyList<PluginAlertSubscriberType> entries,
        IAlertSubscriberSlots slots,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        string? refusal = null) =>
        entries.Count == 0 && !slots.HoldsSlotsOf(pluginTypeId)
            ? null
            : new NativeAlertSubscriberSwap(pluginTypeId, version, entries, slots, ledger, records, logger, refusal);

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
                LogNativeHotInstallAlertSubscriber(_logger, PluginTypeId, Version);
                return null;
            case AlertSubscriberReplacementResult.Failed:
                return Record(AlertSubscriberSwapOutcome.AfterRestart(Version, replacement.Reason ?? "they could not be built"));
        }

        if (_types.Count == 0)
            _ledger.RecordPartsUnloaded(PluginTypeId, PluginPartKinds.AlertSubscribers);
        else
            _ledger.RecordPartsLoaded(PluginTypeId, PluginPartKinds.AlertSubscribers, Version);
        return Record(_refusal is { } refusal
            ? AlertSubscriberSwapOutcome.NotSwapped(Version, refusal)
            : AlertSubscriberSwapOutcome.Live(Version));
    }

    private AlertSubscriberSwapOutcome Record(AlertSubscriberSwapOutcome outcome)
    {
        _records.RecordAlertSubscribers(PluginTypeId, outcome);
        var level = outcome.Swapped ? LogLevel.Information : LogLevel.Warning;
        if (_logger.IsEnabled(level))
        {
            _logger.Log(
                level,
                "Native hot-install: '{PluginTypeId}' {Version} on this replica: {AlertSubscribersOutcome}.",
                PluginTypeId, Version, outcome.Describe());
        }

        return outcome;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Native hot-install: the alert subscriber swap of '{PluginTypeId}' {Version} was superseded by a newer install; its subscribers stay as they are.")]
    private static partial void LogNativeHotInstallAlertSubscriber(ILogger logger, string pluginTypeId, string? version);
}
