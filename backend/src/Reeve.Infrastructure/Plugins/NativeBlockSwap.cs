using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed class NativeBlockSwap
{
    private readonly IReadOnlyList<IWorkflowBlockFactory> _blocks;
    private readonly BootOnlyPartKinds _declared;
    private readonly WorkflowBlockRegistry _registry;
    private readonly NativeBootLedger _ledger;
    private readonly PluginRuntimeRecords _records;
    private readonly ILogger _logger;

    internal NativeBlockSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<IWorkflowBlockFactory> blocks,
        BootOnlyPartKinds declared,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger)
    {
        PluginTypeId = pluginTypeId;
        Version = version;
        _blocks = blocks;
        _declared = declared;
        _registry = registry;
        _ledger = ledger;
        _records = records;
        _logger = logger;
        CriterionFailure = BlockSwapCriterion.FirstDifference(registry.OwnedBy(pluginTypeId), blocks);
    }

    public string PluginTypeId { get; }

    public string? Version { get; }

    public string? CriterionFailure { get; }

    internal static NativeBlockSwap? Prepare(
        string pluginTypeId,
        string? version,
        PluginLoader.NativeFactoryLoadResult load,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger) =>
        load.Blocks.Count == 0 && registry.OwnedBy(pluginTypeId).Count == 0
            ? null
            : new NativeBlockSwap(pluginTypeId, version, load.Blocks, load.BootOnlyParts, registry, ledger, records, logger);

    internal BlockSwapOutcome? Complete(IReadOnlyList<ActivationCall> calls, string? hostFailure, RegistryCommit commit)
    {
        if (CriterionFailure is { } changed)
            return Record(BlockSwapOutcome.AfterRestart(Version, changed));
        if (ActivationShortfall.Of(calls, hostFailure, Version) is { } shortfall)
            return Record(BlockSwapOutcome.NotSwapped(Version, shortfall));

        OwnedBlocksReplaced? replaced = null;
        if (!commit(() => replaced = _registry.ReplaceOwnedBlocks(PluginTypeId, _blocks)))
        {
            _logger.LogInformation(
                "Native hot-install: the block swap of '{PluginTypeId}' {Version} was superseded by a newer install; its blocks stay as they are.",
                PluginTypeId, Version);
            return null;
        }

        _ledger.RecordPartsLoaded(PluginTypeId, BootOnlyPartKinds.WorkflowBlocks, Version);
        return Record(BlockSwapOutcome.Live(Version, replaced?.Refused));
    }

    internal BootOnlyPartsVerdict Verdict() =>
        BootOnlyPartsFunction.Decide(_declared, _ledger.BootOnlyPartsOf(PluginTypeId), Version);

    private BlockSwapOutcome Record(BlockSwapOutcome outcome)
    {
        _records.RecordBlocks(PluginTypeId, outcome);
        _logger.Log(
            outcome is { Swapped: true, Refused.Count: 0 } ? LogLevel.Information : LogLevel.Warning,
            "Native hot-install: '{PluginTypeId}' {Version} on this replica: {BlocksOutcome}.",
            PluginTypeId, Version, outcome.Describe());
        return outcome;
    }
}
