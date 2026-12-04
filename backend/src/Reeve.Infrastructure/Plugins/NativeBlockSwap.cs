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
    private readonly string? _refusal;
    private readonly bool _retiresOwnedBlocks;
    private readonly IReadOnlyCollection<string> _refused;

    internal NativeBlockSwap(
        string pluginTypeId,
        string? version,
        IReadOnlyList<IWorkflowBlockFactory> blocks,
        BootOnlyPartKinds declared,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        bool pooled = false,
        string? refusal = null,
        IReadOnlyCollection<string>? refused = null,
        bool retiresOwnedBlocks = false)
    {
        PluginTypeId = pluginTypeId;
        Version = version;
        _blocks = blocks;
        _declared = declared;
        _registry = registry;
        _ledger = ledger;
        _records = records;
        _logger = logger;
        _refusal = refusal;
        _retiresOwnedBlocks = retiresOwnedBlocks;
        _refused = refused ?? [];
        CriterionFailure = pooled ? null : BlockSwapCriterion.FirstDifference(registry.OwnedBy(pluginTypeId), blocks);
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

    internal static NativeBlockSwap? PreparePooled(
        string pluginTypeId,
        string? version,
        IReadOnlyList<IWorkflowBlockFactory> blocks,
        IReadOnlyCollection<string> refused,
        BootOnlyPartKinds declared,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger) =>
        blocks.Count == 0 && refused.Count == 0 && registry.OwnedBy(pluginTypeId).Count == 0
            ? null
            : new NativeBlockSwap(pluginTypeId, version, blocks, declared, registry, ledger, records, logger, pooled: true, refused: refused);

    internal static NativeBlockSwap PooledRefusal(
        string pluginTypeId,
        string? version,
        string reason,
        BootOnlyPartKinds declared,
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ILogger logger,
        bool retiresOwnedBlocks) =>
        new(pluginTypeId, version, [], declared, registry, ledger, records, logger, pooled: true, refusal: reason, retiresOwnedBlocks: retiresOwnedBlocks);

    internal BlockSwapOutcome? Complete(IReadOnlyList<ActivationCall> calls, string? hostFailure, RegistryCommit commit)
    {
        if (_refusal is { } refusal)
        {
            if (_retiresOwnedBlocks && !RetireOwnedBlocks(commit))
                return null;

            return Record(BlockSwapOutcome.NotSwapped(Version, refusal));
        }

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
        return Record(BlockSwapOutcome.Live(Version, (replaced?.Refused ?? Enumerable.Empty<string>()).Concat(_refused).ToArray()));
    }

    private bool RetireOwnedBlocks(RegistryCommit commit)
    {
        if (!commit(() => _registry.ReplaceOwnedBlocks(PluginTypeId, [])))
        {
            _logger.LogInformation(
                "Native hot-install: the refusal of the blocks of '{PluginTypeId}' {Version} was superseded by a newer install; its blocks stay as they are.",
                PluginTypeId, Version);
            return false;
        }

        _ledger.RecordPartsUnloaded(PluginTypeId, BootOnlyPartKinds.WorkflowBlocks);
        return true;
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
