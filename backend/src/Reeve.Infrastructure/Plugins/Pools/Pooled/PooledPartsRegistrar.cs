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
    private readonly PluginTypeActivationGate activationGate;
    private readonly ILogger<PooledPartsRegistrar> logger;
    private readonly IReadOnlyList<PooledBlockOwner> bootOwners;
    private readonly Lock sync = new();
    private readonly Dictionary<string, PooledBlockOwner> current = new(StringComparer.OrdinalIgnoreCase);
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
        PluginTypeActivationGate activationGate,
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
        this.activationGate = activationGate;
        this.logger = logger;
        this.bootOwners = bootOwners;
        foreach (var owner in bootOwners)
        {
            current[owner.PluginTypeId] = owner;
        }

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
            var blockTypeId = Cut(descriptor.BlockTypeId ?? "(no id)");
            if (SharedPortName(descriptor) is { } shared)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': the port '{Port}' is both an input and an output. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, Cut(shared));
                refused.Add(blockTypeId);
                continue;
            }

            if (TextRefusal(descriptor) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, textRefusal);
                refused.Add(blockTypeId);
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
                var refusal = $"the block '{blockTypeId}' is refused: {Cut(exception.Message)}";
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
        ArgumentNullException.ThrowIfNull(owner);
        MakeCurrent(owner);
        return (await PrepareCurrentAsync(owner, version, declared, cancellationToken).ConfigureAwait(false)).Swap;
    }

    public void Forget(string pluginTypeId)
    {
        lock (sync)
        {
            current.Remove(pluginTypeId);
            late.TryRemove(pluginTypeId, out _);
        }
    }

    public async Task RegisterAtBootAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var budget = new CancellationTokenSource(PooledPluginTypes.DescribeBudget, timeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
            await Task.WhenAll(bootOwners.Select(owner => RegisterAtBootOneAsync(owner, linked.Token, cancellationToken))).ConfigureAwait(false);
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

    private async Task<(NativeBlockSwap? Swap, bool DescribeFailed)> PrepareCurrentAsync(
        PooledBlockOwner owner, string? version, BootOnlyPartKinds declared, CancellationToken cancellationToken)
    {
        PooledBlocks described;
        try
        {
            described = await DescribeAsync(owner, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code is PluginCallCodes.FactoryFailed or PluginCallCodes.TypeNotFound)
        {
            var poolRefusal = $"the pool refused to describe the blocks: {Cut(exception.Message)}";
            logger.LogError(
                "The workflow blocks of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                owner.PluginTypeId, poolRefusal);
            return (NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, poolRefusal, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var reason = exception is OperationCanceledException
                ? "the pool did not describe the blocks in time"
                : $"the pool could not describe the blocks: {Cut(exception.Message)}";
            logger.LogError(
                "The workflow blocks of the pooled plugin type '{PluginTypeId}' are not registered yet: {Reason}. They are registered when a pool replica is published.",
                owner.PluginTypeId, reason);
            AddLateIfCurrent(owner);
            return (NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, reason, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: false), true);
        }

        if (described.Refusal is { } refusal)
        {
            return (NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, refusal, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true), false);
        }

        return (NativeBlockSwap.PreparePooled(
            owner.PluginTypeId, version, described.Factories, described.Refused, declared, blockRegistry, ledger, records, logger), false);
    }

    private async Task RegisterAtBootOneAsync(PooledBlockOwner owner, CancellationToken passToken, CancellationToken stopping)
    {
        try
        {
            await RegisterOneAsync(owner, passToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            if (AddLateIfCurrent(
                    owner,
                    () => records.RecordBlocks(
                        owner.PluginTypeId,
                        BlockSwapOutcome.NotSwapped(owner.Version, "the blocks were not registered within the boot budget"))))
            {
                logger.LogError(
                    "The workflow blocks of the pooled plugin type '{PluginTypeId}' were not registered at boot; they are registered when a pool replica is published.",
                    owner.PluginTypeId);
            }
        }
    }

    private async Task RegisterOneAsync(PooledBlockOwner owner, CancellationToken cancellationToken)
    {
        if (!IsCurrent(owner))
        {
            return;
        }

        var (swap, describeFailed) = await PrepareCurrentAsync(owner, owner.Version, BootOnlyPartKinds.None, cancellationToken).ConfigureAwait(false);
        using var lease = await activationGate.EnterAsync(owner.PluginTypeId, cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(owner))
        {
            return;
        }

        _ = swap?.Complete([], null, CommitWhileCurrent(owner));
        if (!describeFailed)
        {
            RemoveLate(owner);
        }
    }

    private void MakeCurrent(PooledBlockOwner owner)
    {
        lock (sync)
        {
            current[owner.PluginTypeId] = owner;
            late.TryRemove(owner.PluginTypeId, out _);
        }
    }

    private void RemoveLate(PooledBlockOwner owner)
    {
        lock (sync)
        {
            if (late.TryGetValue(owner.PluginTypeId, out var held) && ReferenceEquals(held, owner))
            {
                late.TryRemove(owner.PluginTypeId, out _);
            }
        }
    }

    private bool IsCurrent(PooledBlockOwner owner)
    {
        lock (sync)
        {
            return IsCurrentLocked(owner);
        }
    }

    private bool IsCurrentLocked(PooledBlockOwner owner) =>
        current.TryGetValue(owner.PluginTypeId, out var held) && ReferenceEquals(held, owner);

    private bool AddLateIfCurrent(PooledBlockOwner owner, Action? whileHeld = null)
    {
        lock (sync)
        {
            if (!IsCurrentLocked(owner))
            {
                return false;
            }

            if (late.TryAdd(owner.PluginTypeId, owner))
            {
                lateAdded.Release();
            }

            whileHeld?.Invoke();
            return true;
        }
    }

    private RegistryCommit CommitWhileCurrent(PooledBlockOwner owner) => write =>
    {
        lock (sync)
        {
            if (!IsCurrentLocked(owner))
            {
                return false;
            }

            write();
            return true;
        }
    };

    private static string Cut(string text) => PoolCallLimits.CutMessage(text)!;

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

    private static string? TextRefusal(BlockTypeDescriptor descriptor)
    {
        foreach (var text in TextsOf(descriptor))
        {
            if (text is null)
            {
                return "a text of the description is missing";
            }

            if (text.Length > PoolCallLimits.MaxErrorMessageLength)
            {
                return $"the text '{Cut(text)}' is longer than {PoolCallLimits.MaxErrorMessageLength} characters";
            }
        }

        return null;
    }

    private static IEnumerable<string?> TextsOf(BlockTypeDescriptor descriptor)
    {
        yield return descriptor.BlockTypeId;
        yield return descriptor.DisplayName;
        yield return descriptor.Description;
        yield return descriptor.Category;
        if (descriptor.Source is { } source)
        {
            yield return source;
        }

        if (descriptor.RunsWorkflowFrom is { } runsWorkflowFrom)
        {
            yield return runsWorkflowFrom;
        }

        foreach (var text in descriptor.Inputs.Concat(descriptor.Outputs).SelectMany(TextsOf))
        {
            yield return text;
        }

        foreach (var field in descriptor.ConfigurationSchema)
        {
            yield return field.Name;
            yield return field.Label;
            if (field.DefaultValue is { } defaultValue)
            {
                yield return defaultValue;
            }

            if (field.Description is { } description)
            {
                yield return description;
            }

            foreach (var allowed in field.AllowedValues ?? [])
            {
                yield return allowed;
            }
        }

        foreach (var parameter in descriptor.TypeParameters)
        {
            yield return parameter.Name;
            foreach (var constraint in parameter.Constraints)
            {
                yield return constraint;
            }
        }

        foreach (var canvas in descriptor.SubCanvases)
        {
            yield return canvas.Name;
            foreach (var text in canvas.Inputs.Concat(canvas.Outputs).SelectMany(TextsOf))
            {
                yield return text;
            }
        }
    }

    private static IEnumerable<string?> TextsOf(BlockPortDescriptor port)
    {
        yield return port.Name;
        yield return port.DisplayName;
        yield return port.Type;
        foreach (var allowed in port.AllowedValues ?? [])
        {
            yield return allowed;
        }

        foreach (var variable in port.ScopeVariables)
        {
            yield return variable.Name;
            yield return variable.Type;
        }
    }

    private static string? SharedPortName(BlockTypeDescriptor descriptor) =>
        descriptor.Inputs
            .Select(input => input.Name)
            .FirstOrDefault(name => descriptor.Outputs.Any(output => string.Equals(output.Name, name, StringComparison.Ordinal)));

    private static async Task WaitForLossAsync(PoolReplica replica, CancellationToken cancellationToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
