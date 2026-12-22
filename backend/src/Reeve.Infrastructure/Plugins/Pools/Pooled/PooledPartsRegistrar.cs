using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed class PooledPartsRegistrar(
    PooledPartsDescriber describer,
    WorkflowBlockRegistry blockRegistry,
    PluginRuntimeRecords records,
    IPoolAssignments assignments,
    IAlertSubscriberSlots alertSlots,
    PluginTypeApplyGate gate,
    ILogger<PooledPartsRegistrar> logger)
{
    private readonly Lock sync = new();
    private readonly Dictionary<string, PooledPartsOwner> current = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> withdrawals = new(StringComparer.OrdinalIgnoreCase);

    public async Task RegisterAsync(PooledPartsOwner owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var parts = describer.Describe(owner);
        lock (sync)
        {
            if (owner.Declared.Parts.Blocks.Count + owner.Declared.Parts.AlertSubscribers.Count == 0)
            {
                current.Remove(owner.PluginTypeId);
            }
            else
            {
                current[owner.PluginTypeId] = owner;
            }
        }

        if (parts.Blocks.Count + parts.Refused.Count + blockRegistry.OwnedBy(owner.PluginTypeId).Count > 0)
        {
            var replaced = blockRegistry.ReplaceOwnedBlocks(owner.PluginTypeId, parts.Blocks);
            Record(owner, BlockSwapOutcome.Live(owner.Version, [.. replaced.Refused, .. parts.Refused]));
        }

        await ReplaceSubscribersAsync(owner, parts.AlertSubscribers, refusal: null, cancellationToken).ConfigureAwait(false);
    }

    public Task WithdrawAsync(PooledTypeRefusal refusal)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        var withdrawal = CurrentOf(refusal.PluginTypeId) is { } owner
            && string.Equals(owner.Version, refusal.Version, StringComparison.Ordinal) && owner.Build == refusal.Build
                ? WithdrawOwnerAsync(owner, PoolCallLimits.CutMessage(refusal.Problem))
                : Task.CompletedTask;
        lock (sync)
        {
            withdrawals[refusal.PluginTypeId] = withdrawal;
        }

        return withdrawal;
    }

    public Task Withdrawn(string pluginTypeId)
    {
        lock (sync)
        {
            return withdrawals.GetValueOrDefault(pluginTypeId) ?? Task.CompletedTask;
        }
    }

    internal void Withdraw(PooledTypeRefusal refusal)
    {
        if (string.Equals(assignments.PoolOf(refusal.PluginTypeId), refusal.PoolId, StringComparison.Ordinal))
        {
            _ = WithdrawAsync(refusal);
        }
    }

    internal IReadOnlyList<PooledPartsOwner> Owners()
    {
        lock (sync)
        {
            return [.. current.Values];
        }
    }

    internal PooledPartsOwner? CurrentOf(string pluginTypeId)
    {
        lock (sync)
        {
            return current.GetValueOrDefault(pluginTypeId);
        }
    }

    public void Forget(string pluginTypeId)
    {
        lock (sync)
        {
            current.Remove(pluginTypeId);
        }
    }

    private async Task WithdrawOwnerAsync(PooledPartsOwner owner, string reason)
    {
        try
        {
            using var exclusive = await gate.EnterAsync(CancellationToken.None).ConfigureAwait(false);
            if (!ReferenceEquals(CurrentOf(owner.PluginTypeId), owner))
            {
                return;
            }

            _ = blockRegistry.ReplaceOwnedBlocks(owner.PluginTypeId, []);
            Record(owner, BlockSwapOutcome.NotSwapped(owner.Version, reason));
            await ReplaceSubscribersAsync(owner, [], reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "The workflow blocks and alert subscribers of the refused plugin type '{PluginTypeId}' could not be withdrawn.",
                owner.PluginTypeId);
        }
    }

    private async Task ReplaceSubscribersAsync(
        PooledPartsOwner owner, IReadOnlyList<string> names, string? refusal, CancellationToken cancellationToken)
    {
        if (names.Count == 0 && !alertSlots.HoldsSlotsOf(owner.PluginTypeId))
        {
            return;
        }

        var replacement = await alertSlots.ReplaceOwnedAsync(
            owner.PluginTypeId,
            [.. names.Select(name => new PluginAlertSubscriberType(typeof(PooledAlertSubscriber), owner.PluginTypeId, owner.RequestedFallback) { Name = name, Pooled = owner })],
            cancellationToken).ConfigureAwait(false);
        var outcome = (replacement.Failure ?? refusal) is { } problem
            ? AlertSubscriberSwapOutcome.NotSwapped(owner.Version, problem)
            : AlertSubscriberSwapOutcome.Live(owner.Version);
        records.RecordAlertSubscribers(owner.PluginTypeId, outcome);
        logger.Log(
            outcome.Swapped ? LogLevel.Information : LogLevel.Warning,
            "The alert subscribers of the plugin type '{PluginTypeId}' {Version} on this replica: {Outcome}.",
            owner.PluginTypeId, owner.Version, outcome.Describe());
        if (replacement.Failure is { } failure)
        {
            throw new InvalidOperationException($"The alert subscribers of the plugin type '{owner.PluginTypeId}' could not be replaced: {failure}.");
        }
    }

    private void Record(PooledPartsOwner owner, BlockSwapOutcome outcome)
    {
        records.RecordBlocks(owner.PluginTypeId, outcome);
        logger.Log(
            outcome is { Swapped: true, Refused.Count: 0 } ? LogLevel.Information : LogLevel.Warning,
            "The workflow blocks of the plugin type '{PluginTypeId}' {Version} on this replica: {Outcome}.",
            owner.PluginTypeId, owner.Version, outcome.Describe());
    }
}
