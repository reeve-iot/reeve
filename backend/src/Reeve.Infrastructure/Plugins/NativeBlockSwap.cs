using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class NativeBlockSwap
{
    private readonly IReadOnlyList<IWorkflowBlockFactory> _blocks;
    private readonly WorkflowBlockRegistry _registry;
    private readonly NativeBootLedger _ledger;
    private readonly PluginRuntimeRecords _records;
    private readonly ILogger _logger;
    private readonly string? _refusal;
    private readonly bool _retiresOwnedBlocks;
    private readonly IReadOnlyCollection<string> _refused;

    internal NativeBlockSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<IWorkflowBlockFactory> blocks,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        string? refusal = null,
        IReadOnlyCollection<string>? refused = null,
        bool retiresOwnedBlocks = false)
    {
        PluginTypeId = pluginTypeId;
        Version = version;
        _blocks = blocks;
        _registry = registry;
        _ledger = ledger;
        _records = records;
        _logger = logger;
        _refusal = refusal;
        _retiresOwnedBlocks = retiresOwnedBlocks;
        _refused = refused ?? [];
    }

    public string PluginTypeId { get; }

    public string? Version { get; }

    internal static NativeBlockSwap? Prepare(
        string pluginTypeId,
        string? version,
        IReadOnlyList<IWorkflowBlockFactory> blocks,
        IReadOnlyCollection<string> refused,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger) =>
        blocks.Count == 0 && refused.Count == 0 && registry.OwnedBy(pluginTypeId).Count == 0
            ? null
            : new NativeBlockSwap(pluginTypeId, version, blocks, registry, ledger, records, logger, refused: refused);

    internal static NativeBlockSwap PooledRefusal(
        string pluginTypeId,
        string? version,
        string reason,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        bool retiresOwnedBlocks) =>
        new(pluginTypeId, version, [], registry, ledger, records, logger, refusal: reason, retiresOwnedBlocks: retiresOwnedBlocks);

    internal BlockSwapOutcome? Complete(IReadOnlyList<ActivationCall> calls, string? hostFailure, RegistryCommit commit)
    {
        if (_refusal is { } refusal)
        {
            if (_retiresOwnedBlocks && !RetireOwnedBlocks(commit))
                return null;

            return Record(BlockSwapOutcome.NotSwapped(Version, refusal));
        }

        if (ActivationShortfall.Of(calls, hostFailure, Version) is { } shortfall)
            return Record(BlockSwapOutcome.NotSwapped(Version, shortfall));

        OwnedBlocksReplaced? replaced = null;
        if (!commit(() => replaced = _registry.ReplaceOwnedBlocks(PluginTypeId, _blocks)))
        {
            LogNativeHotInstallBlockSwap(_logger, PluginTypeId, Version);
            return null;
        }

        _ledger.RecordPartsLoaded(PluginTypeId, PluginPartKinds.WorkflowBlocks, Version);
        return Record(BlockSwapOutcome.Live(Version, (replaced?.Refused ?? Enumerable.Empty<string>()).Concat(_refused).ToArray()));
    }

    private bool RetireOwnedBlocks(RegistryCommit commit)
    {
        if (!commit(() => _registry.ReplaceOwnedBlocks(PluginTypeId, [])))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                LogNativeHotInstallRefusalBlocks(_logger, PluginTypeId, Version);
            }
            return false;
        }

        _ledger.RecordPartsUnloaded(PluginTypeId, PluginPartKinds.WorkflowBlocks);
        return true;
    }

    private BlockSwapOutcome Record(BlockSwapOutcome outcome)
    {
        _records.RecordBlocks(PluginTypeId, outcome);
        var level = outcome is { Swapped: true, Refused.Count: 0 } ? LogLevel.Information : LogLevel.Warning;
        if (_logger.IsEnabled(level))
        {
            _logger.Log(
                level,
                "Native hot-install: '{PluginTypeId}' {Version} on this replica: {BlocksOutcome}.",
                PluginTypeId, Version, outcome.Describe());
        }

        return outcome;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Native hot-install: the block swap of '{PluginTypeId}' {Version} was superseded by a newer install; its blocks stay as they are.")]
    private static partial void LogNativeHotInstallBlockSwap(ILogger logger, string pluginTypeId, string? version);

    [LoggerMessage(Level = LogLevel.Information, Message = "Native hot-install: the refusal of the blocks of '{PluginTypeId}' {Version} was superseded by a newer install; its blocks stay as they are.")]
    private static partial void LogNativeHotInstallRefusalBlocks(ILogger logger, string pluginTypeId, string? version);
}
