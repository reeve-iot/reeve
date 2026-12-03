using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledBlocks(IReadOnlyList<IWorkflowBlockFactory> Factories, string? Refusal)
{
    public IReadOnlyList<string> Refused { get; init; } = [];
}

internal sealed class PooledPartsRegistrar : IWorkflowBootHold
{
    private readonly IPooledPluginTypes types;
    private readonly IPluginAssemblyPaths assemblyPaths;
    private readonly IWorkflowTypeRegistry typeRegistry;
    private readonly WorkflowBlockRegistry blockRegistry;
    private readonly NativeBootLedger ledger;
    private readonly PluginRuntimeRecords records;
    private readonly IPoolReplicas replicas;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<PooledPartsRegistrar> logger;
    private readonly ConcurrentDictionary<string, PooledBlockOwner> late = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim lateAdded = new(0);
    private volatile bool bootPassEnded;

    public PooledPartsRegistrar(
        IPooledPluginTypes types,
        IPluginAssemblyPaths assemblyPaths,
        IWorkflowTypeRegistry typeRegistry,
        WorkflowBlockRegistry blockRegistry,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        IPoolReplicas replicas,
        ISafeModeState safeMode,
        TimeProvider timeProvider,
        ILogger<PooledPartsRegistrar> logger,
        IReadOnlyList<PooledBlockOwner> bootOwners)
    {
        this.types = types;
        this.assemblyPaths = assemblyPaths;
        this.typeRegistry = typeRegistry;
        this.blockRegistry = blockRegistry;
        this.ledger = ledger;
        this.records = records;
        this.replicas = replicas;
        this.timeProvider = timeProvider;
        this.logger = logger;
        bootPassEnded = bootOwners.Count == 0 || safeMode.IsActive;
    }

    public bool BootPassEnded => bootPassEnded;

    public bool IsHolding => !bootPassEnded;

    internal bool IsLate(string pluginTypeId) => late.ContainsKey(pluginTypeId);

    public async Task<PooledBlocks> DescribeAsync(PooledBlockOwner owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (SelectionRefusal(owner) is { } selectionRefusal)
        {
            logger.LogError(
                "The workflow blocks of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                owner.PluginTypeId, selectionRefusal);
            return new PooledBlocks([], selectionRefusal);
        }

        var parts = await types.ResolvePartsAsync(owner.PluginTypeId, owner.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var factories = new List<IWorkflowBlockFactory>();
        var refused = new List<string>();
        foreach (var descriptor in parts.Blocks)
        {
            if (SharedPortName(descriptor) is { } shared)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': the port '{Port}' is both an input and an output. The plugin's other blocks load.",
                    descriptor.BlockTypeId, owner.PluginTypeId, shared);
                refused.Add(descriptor.BlockTypeId);
                continue;
            }

            try
            {
                var factory = new PooledWorkflowBlockFactory(owner, descriptor);
                _ = BlockShape.FromPlugin(factory, typeRegistry);
                factories.Add(factory);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var refusal = $"the block '{descriptor.BlockTypeId}' is refused: {exception.Message}";
                logger.LogError(
                    "The workflow blocks of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                    owner.PluginTypeId, refusal);
                return new PooledBlocks([], refusal);
            }
        }

        return new PooledBlocks(factories, null) { Refused = refused };
    }

    public async Task<NativeBlockSwap?> PrepareAsync(
        PooledBlockOwner owner, string? version, BootOnlyPartKinds declared, CancellationToken cancellationToken)
    {
        PooledBlocks described;
        try
        {
            described = await DescribeAsync(owner, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var reason = exception is OperationCanceledException
                ? "the pool did not describe the blocks in time"
                : $"the pool could not describe the blocks: {PoolCallLimits.CutMessage(exception.Message)}";
            logger.LogError(
                "The workflow blocks of the pooled plugin type '{PluginTypeId}' are not registered yet: {Reason}. They are registered when a pool replica is published.",
                owner.PluginTypeId, reason);
            AddLate(owner);
            return NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, reason, declared, blockRegistry, ledger, records, logger);
        }

        if (described.Refusal is { } refusal)
        {
            AddLate(owner);
            return NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, refusal, declared, blockRegistry, ledger, records, logger);
        }

        late.TryRemove(owner.PluginTypeId, out _);
        return NativeBlockSwap.PreparePooled(
            owner.PluginTypeId, version, described.Factories, described.Refused, declared, blockRegistry, ledger, records, logger);
    }

    public async Task RegisterAtBootAsync(IReadOnlyList<PooledBlockOwner> owners, CancellationToken cancellationToken)
    {
        try
        {
            using var budget = new CancellationTokenSource(PooledPluginTypes.DescribeBudget, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            var registered = await Task.WhenAll(owners.Select(owner => RegisterAtBootOneAsync(owner, linked.Token, cancellationToken))).ConfigureAwait(false);
            for (var index = 0; index < owners.Count; index++)
            {
                if (!registered[index])
                {
                    logger.LogError(
                        "The workflow blocks of the pooled plugin type '{PluginTypeId}' were not registered at boot; they are registered when a pool replica is published.",
                        owners[index].PluginTypeId);
                }
            }
        }
        finally
        {
            bootPassEnded = true;
        }
    }

    public async Task RegisterLateAsync(CancellationToken cancellationToken)
    {
        while (!late.IsEmpty)
        {
            var replica = await replicas.WaitForLocalAsync(PoolIds.Default, cancellationToken).ConfigureAwait(false);
            foreach (var owner in late.Values.ToArray())
            {
                await RegisterOneAsync(owner, cancellationToken).ConfigureAwait(false);
            }

            if (late.IsEmpty)
            {
                return;
            }

            await WaitForLossAsync(replica, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task WaitForLateOwnersAsync(CancellationToken cancellationToken) =>
        late.IsEmpty ? lateAdded.WaitAsync(cancellationToken) : Task.CompletedTask;

    private async Task<bool> RegisterAtBootOneAsync(
        PooledBlockOwner owner, CancellationToken passToken, CancellationToken stopping)
    {
        try
        {
            return await RegisterOneAsync(owner, passToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            records.RecordBlocks(
                owner.PluginTypeId,
                BlockSwapOutcome.NotSwapped(owner.Version, "the pool did not describe the blocks within the boot budget"));
            AddLate(owner);
            return false;
        }
    }

    private async Task<bool> RegisterOneAsync(PooledBlockOwner owner, CancellationToken cancellationToken)
    {
        var swap = await PrepareAsync(owner, owner.Version, BootOnlyPartKinds.None, cancellationToken).ConfigureAwait(false);
        if (swap is null)
        {
            return true;
        }

        var outcome = swap.Complete([], null, RegistryCommits.Immediate);
        return outcome is { Swapped: true };
    }

    private string? SelectionRefusal(PooledBlockOwner owner)
    {
        var selection = assemblyPaths.Resolve(owner.PluginTypeId);
        return selection switch
        {
            PluginAssemblyPathSelection.Resolved resolved when SamePath(resolved.Path, owner.AssemblyPath) => null,
            PluginAssemblyPathSelection.Resolved => $"the plugin type '{owner.PluginTypeId}' resolves to another installed assembly than the one the loader chose",
            PluginAssemblyPathSelection.Refused refused => $"the installed assembly of '{owner.PluginTypeId}' is refused: {refused.Reason.Describe()}",
            _ => $"no installed assembly is selected for '{owner.PluginTypeId}'",
        };
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? SharedPortName(BlockTypeDescriptor descriptor) =>
        descriptor.Inputs
            .Select(input => input.Name)
            .FirstOrDefault(name => descriptor.Outputs.Any(output => string.Equals(output.Name, name, StringComparison.Ordinal)));

    private void AddLate(PooledBlockOwner owner)
    {
        late[owner.PluginTypeId] = owner;
        lateAdded.Release();
    }

    private static async Task WaitForLossAsync(PoolReplica replica, CancellationToken cancellationToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
