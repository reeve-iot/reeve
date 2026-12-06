using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Common;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Workloads.Abstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed partial class NativeBlockRetirements
{
    public const string RefusedStartCode = "plugin-uninstalled";

    public static readonly TimeSpan MaximumWaitBudget = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private sealed class Retirement(string pluginTypeId, IReadOnlySet<string> blockTypeIds)
    {
        public string PluginTypeId { get; } = pluginTypeId;

        public IReadOnlySet<string> BlockTypeIds { get; } = blockTypeIds;

        public CancellationTokenSource Ended { get; } = new();

        public Task<BlockRetirementOutcome>? Settled { get; set; }

        public BlockRetirementOutcome Outcome(BlockRetirementOutcome outcome) => outcome with { BlockTypeIds = BlockTypeIds };
    }

    private readonly Lock _lock = new();
    [SingleNodeState("The block retirements this process is carrying out for its own registry. A peer replica retires from its own registry, and a restarted process starts with none and registers the blocks of every installed type again at boot.")]
    private readonly Dictionary<string, Retirement> _active = new(StringComparer.OrdinalIgnoreCase);
    [SingleNodeState("The owner of each block this process is retiring, read to refuse new runs of the block. A peer replica refuses from its own retirements, and a restarted process starts with none.")]
    private volatile Dictionary<string, string> _retiringOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly WorkflowBlockRegistry _registry;
    private readonly NativeBootLedger _ledger;
    private readonly PluginRuntimeRecords _records;
    private readonly PluginTypeActivationGate _gate;
    private readonly ILiveRunsUsingBlocks _liveRuns;
    private readonly TimeProvider _time;
    private readonly CancellationToken _stopping;
    private readonly ILogger<NativeBlockRetirements> _logger;

    public NativeBlockRetirements(
        WorkflowBlockRegistry registry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        PluginTypeActivationGate gate,
        ILiveRunsUsingBlocks liveRuns,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ILogger<NativeBlockRetirements> logger,
        TimeSpan? actionTimeBudget = null)
    {
        _registry = registry;
        _ledger = ledger;
        _records = records;
        _gate = gate;
        _liveRuns = liveRuns;
        _time = time;
        _stopping = lifetime.ApplicationStopping;
        _logger = logger;
        WaitBudget = actionTimeBudget is { } action && action < MaximumWaitBudget ? action : MaximumWaitBudget;
    }

    public TimeSpan WaitBudget { get; }

    public bool AnyRetiring => _retiringOwners.Count > 0;

    public string? RetiringOwnerOf(string blockTypeId) => _retiringOwners.GetValueOrDefault(blockTypeId);

    public Task<BlockRetirementOutcome>? Begin(string pluginTypeId)
    {
        var blockTypeIds = _registry.OwnedBy(pluginTypeId)
            .Select(factory => factory.BlockTypeId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (blockTypeIds.Count == 0)
            return null;

        Retirement retirement;
        lock (_lock)
        {
            if (_active.TryGetValue(pluginTypeId, out var current))
                return current.Settled;
            retirement = new Retirement(pluginTypeId, blockTypeIds);
            _active[pluginTypeId] = retirement;
            PublishOwners();
            _records.RecordRetirement(pluginTypeId, retirement.Outcome(BlockRetirementOutcome.Waiting));
            retirement.Settled = Task.Run(() => SettleAsync(retirement), CancellationToken.None);
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            var loggedPluginTypeId = LogValue.Safe(pluginTypeId);
            LogPluginUninstallRetiringNativeBlock(_logger, loggedPluginTypeId, blockTypeIds.Count);
        }
        return retirement.Settled;
    }

    public void End(string pluginTypeId)
    {
        bool ended;
        lock (_lock)
        {
            ended = _active.Remove(pluginTypeId, out var retirement);
            if (ended)
            {
                retirement!.Ended.Cancel();
                PublishOwners();
            }

            _records.ForgetRetirement(pluginTypeId);
        }

        if (!ended)
            return;
        LogPluginInstallInstalledAgainBlock(_logger, pluginTypeId);
    }

    private async Task<BlockRetirementOutcome> SettleAsync(Retirement retirement)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(retirement.Ended.Token, _stopping);
        var token = linked.Token;
        var deadline = _time.GetUtcNow() + WaitBudget;
        try
        {
            while (true)
            {
                IReadOnlyList<LiveBlockRun> runs = [];
                string? unread = null;
                try
                {
                    runs = await _liveRuns.ListAsync(retirement.BlockTypeIds, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (!token.IsCancellationRequested)
                {
                    unread = $"the live runs could not be read: {exception.Message}";
                    _logger.LogWarning(exception,
                        "Plugin uninstall: the live runs that use the blocks of '{PluginTypeId}' could not be read; trying again.",
                        LogValue.Safe(retirement.PluginTypeId));
                }

                if (unread is null && runs.Count == 0)
                    return await RemoveAsync(retirement, token).ConfigureAwait(false);

                var remaining = deadline - _time.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                    return Keep(retirement, retirement.Outcome(BlockRetirementOutcome.Kept(runs, unread)));

                await Task.Delay(remaining < PollInterval ? remaining : PollInterval, _time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return retirement.Ended.IsCancellationRequested
                ? BlockRetirementOutcome.Ended("the type was installed again, and its install decides about the blocks")
                : BlockRetirementOutcome.Ended("the replica is stopping, and its restart drops the blocks");
        }
    }

    private async Task<BlockRetirementOutcome> RemoveAsync(Retirement retirement, CancellationToken token)
    {
        using (await _gate.EnterAsync(retirement.PluginTypeId, token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            var removed = _registry.RemoveOwnedBlocks(retirement.PluginTypeId, retirement.BlockTypeIds);
            _ledger.RecordPartsUnloaded(retirement.PluginTypeId, PluginPartKinds.WorkflowBlocks);
            lock (_lock)
            {
                _active.Remove(retirement.PluginTypeId);
                PublishOwners();
                _records.RecordRetirement(retirement.PluginTypeId, retirement.Outcome(BlockRetirementOutcome.Removed));
            }

            if (_logger.IsEnabled(LogLevel.Information))
            {
                var pluginTypeId = LogValue.Safe(retirement.PluginTypeId);
                LogPluginUninstallNoLiveRun(_logger, pluginTypeId, removed.Count);
            }
            return retirement.Outcome(BlockRetirementOutcome.Removed);
        }
    }

    private BlockRetirementOutcome Keep(Retirement retirement, BlockRetirementOutcome kept)
    {
        lock (_lock)
        {
            if (!_active.TryGetValue(retirement.PluginTypeId, out var current) || !ReferenceEquals(current, retirement))
                throw new OperationCanceledException(retirement.Ended.Token);
            _records.RecordRetirement(retirement.PluginTypeId, kept);
        }

        _logger.LogWarning(
            "Plugin uninstall: '{PluginTypeId}' on this replica: {Outcome}; starts that use them stay refused until the restart.",
            LogValue.Safe(retirement.PluginTypeId), kept.Describe());
        return kept;
    }

    private void PublishOwners()
    {
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var retirement in _active.Values)
            foreach (var blockTypeId in retirement.BlockTypeIds)
                owners[blockTypeId] = retirement.PluginTypeId;
        _retiringOwners = owners;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: '{PluginTypeId}' is retiring its {BlockCount} native block(s) on this replica; new starts that use them are refused.")]
    private static partial void LogPluginUninstallRetiringNativeBlock(ILogger logger, string pluginTypeId, int blockCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin install: '{PluginTypeId}' is installed again; its block retirement and start refusal end on this replica.")]
    private static partial void LogPluginInstallInstalledAgainBlock(ILogger logger, string pluginTypeId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin uninstall: no live run uses the blocks of '{PluginTypeId}'; removed {BlockCount} block(s) on this replica.")]
    private static partial void LogPluginUninstallNoLiveRun(ILogger logger, string pluginTypeId, int blockCount);
}
