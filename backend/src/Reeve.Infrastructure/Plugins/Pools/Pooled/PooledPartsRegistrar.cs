using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PooledParts(
    IReadOnlyList<IWorkflowBlockFactory> Blocks,
    IReadOnlyList<TriggerTypeDescriptor> Triggers,
    IReadOnlyList<string> AlertSubscribers,
    string? Refusal,
    string? BlockRefusal)
{
    public IReadOnlyList<string> Refused { get; init; } = [];
}

internal sealed record PreparedPooledParts(NativeBlockSwap? Blocks, PooledTriggerSwap? Triggers, NativeAlertSubscriberSwap? AlertSubscribers);

internal sealed class PooledPartsRegistrar : IWorkflowBootHold
{
    private readonly IPooledPluginTypes types;
    private readonly IPluginAssemblyPaths assemblyPaths;
    private readonly IWorkflowTypeRegistry typeRegistry;
    private readonly WorkflowBlockRegistry blockRegistry;
    private readonly TriggerPluginRegistry triggerRegistry;
    private readonly AutomationTriggerReloader triggerReloader;
    private readonly NativeBootLedger ledger;
    private readonly PluginRuntimeRecords records;
    private readonly IPoolReplicas replicas;
    private readonly TimeProvider timeProvider;
    private readonly PluginTypeActivationGate activationGate;
    private readonly PooledTriggerServices triggerServices;
    private readonly Repairs.IAlertSubscriberSlots alertSlots;
    private readonly ILogger<PooledPartsRegistrar> logger;
    private readonly IReadOnlyList<PooledPartsOwner> bootOwners;
    private readonly Lock sync = new();
    private readonly Dictionary<string, PooledPartsOwner> current = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PooledPartsOwner> late = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim lateAdded = new(0);
    private volatile bool bootPassEnded;

    public PooledPartsRegistrar(
        IPooledPluginTypes types,
        IPluginAssemblyPaths assemblyPaths,
        IWorkflowTypeRegistry typeRegistry,
        WorkflowBlockRegistry blockRegistry,
        TriggerPluginRegistry triggerRegistry,
        AutomationTriggerReloader triggerReloader,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        IPoolReplicas replicas,
        ISafeModeState safeMode,
        TimeProvider timeProvider,
        PluginTypeActivationGate activationGate,
        PooledTriggerServices triggerServices,
        Repairs.IAlertSubscriberSlots alertSlots,
        ILogger<PooledPartsRegistrar> logger,
        IReadOnlyList<PooledPartsOwner> bootOwners)
    {
        this.types = types;
        this.assemblyPaths = assemblyPaths;
        this.typeRegistry = typeRegistry;
        this.blockRegistry = blockRegistry;
        this.triggerRegistry = triggerRegistry;
        this.triggerReloader = triggerReloader;
        this.ledger = ledger;
        this.records = records;
        this.replicas = replicas;
        this.timeProvider = timeProvider;
        this.activationGate = activationGate;
        this.triggerServices = triggerServices;
        this.alertSlots = alertSlots;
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

    public async Task<PooledParts> DescribeAsync(PooledPartsOwner owner, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (SelectionRefusal(owner) is { } selectionRefusal)
        {
            logger.LogError(
                "The workflow blocks, trigger types and alert subscribers of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                owner.PluginTypeId, selectionRefusal);
            return new PooledParts([], [], [], selectionRefusal, null);
        }

        var parts = await types.ResolvePartsAsync(owner.PluginTypeId, owner.AssemblyPath, cancellationToken).ConfigureAwait(false);
        var triggers = DescribedTriggers(owner, parts.Triggers);
        var alertSubscribers = DescribedAlertSubscribers(owner, parts.AlertSubscribers);
        var factories = new List<IWorkflowBlockFactory>();
        var refused = new List<string>();
        foreach (var descriptor in parts.Blocks)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled block of '{PluginTypeId}': the description carries a null entry. The plugin's other blocks load.",
                    owner.PluginTypeId);
                refused.Add("(null entry)");
                continue;
            }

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
                return new PooledParts([], triggers, alertSubscribers, null, refusal);
            }
        }

        return new PooledParts(factories, triggers, alertSubscribers, null, null) { Refused = refused };
    }

    public async Task<PreparedPooledParts> PrepareAsync(
        PooledPartsOwner owner, string? version, BootOnlyPartKinds declared, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(owner);
        MakeCurrent(owner);
        return (await PrepareCurrentAsync(owner, version, declared, cancellationToken).ConfigureAwait(false)).Prepared;
    }

    public PooledTriggerSwap? PrepareTriggerRemoval(string pluginTypeId, string? version) =>
        triggerRegistry.OwnedBy(pluginTypeId).Count == 0
            ? null
            : new PooledTriggerSwap(pluginTypeId, version, [], triggerRegistry, triggerReloader, logger);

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

    private async Task<(PreparedPooledParts Prepared, bool DescribeFailed)> PrepareCurrentAsync(
        PooledPartsOwner owner, string? version, BootOnlyPartKinds declared, CancellationToken cancellationToken)
    {
        PooledParts described;
        try
        {
            described = await DescribeAsync(owner, cancellationToken).ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (exception.Code is PluginCallCodes.FactoryFailed or PluginCallCodes.TypeNotFound or PluginCallCodes.HostTypeMissing)
        {
            var poolRefusal = $"the pool refused to describe the parts: {Cut(exception.Message)}";
            logger.LogError(
                "The workflow blocks, trigger types and alert subscribers of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                owner.PluginTypeId, poolRefusal);
            return (RefusedParts(owner, version, poolRefusal, declared), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var reason = exception is OperationCanceledException
                ? "the pool did not describe the parts in time"
                : $"the pool could not describe the parts: {Cut(exception.Message)}";
            logger.LogError(
                "The workflow blocks, trigger types and alert subscribers of the pooled plugin type '{PluginTypeId}' are not registered yet: {Reason}. They are registered when a pool replica is published.",
                owner.PluginTypeId, reason);
            AddLateIfCurrent(owner);
            return (new PreparedPooledParts(
                NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, reason, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: false),
                null,
                null), true);
        }

        if (described.Refusal is { } refusal)
        {
            return (RefusedParts(owner, version, refusal, declared), false);
        }

        var blocks = described.BlockRefusal is { } blockRefusal
            ? NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, blockRefusal, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true)
            : NativeBlockSwap.PreparePooled(
                owner.PluginTypeId, version, described.Blocks, described.Refused, declared, blockRegistry, ledger, records, logger);
        var subscribers = PrepareSubscribers(owner, version, described.AlertSubscribers, declared);
        var triggerFactories = described.Triggers
            .Select(descriptor => new PooledTriggerFactory(owner, descriptor, triggerServices))
            .ToArray();
        var triggers = triggerFactories.Length == 0 && triggerRegistry.OwnedBy(owner.PluginTypeId).Count == 0
            ? null
            : new PooledTriggerSwap(owner.PluginTypeId, version, triggerFactories, triggerRegistry, triggerReloader, logger);
        return (new PreparedPooledParts(blocks, triggers, subscribers), false);
    }

    private PreparedPooledParts RefusedParts(PooledPartsOwner owner, string? version, string refusal, BootOnlyPartKinds declared) =>
        new(
            NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, refusal, declared, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true),
            triggerRegistry.OwnedBy(owner.PluginTypeId).Count == 0
                ? null
                : new PooledTriggerSwap(owner.PluginTypeId, version, [], triggerRegistry, triggerReloader, logger),
            PrepareSubscribers(owner, version, [], declared, refusal));

    private NativeAlertSubscriberSwap? PrepareSubscribers(
        PooledPartsOwner owner, string? version, IReadOnlyList<string> names, BootOnlyPartKinds declared, string? refusal = null) =>
        NativeAlertSubscriberSwap.PreparePooled(
            owner.PluginTypeId,
            version,
            [.. names.Select(name => new PluginAlertSubscriberType(typeof(PooledAlertSubscriber), owner.PluginTypeId, owner.RequestedFallback) { Name = name, Pooled = owner })],
            declared,
            alertSlots,
            ledger,
            records,
            logger,
            refusal);

    private async Task RegisterAtBootOneAsync(PooledPartsOwner owner, CancellationToken passToken, CancellationToken stopping)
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

    private async Task RegisterOneAsync(PooledPartsOwner owner, CancellationToken cancellationToken)
    {
        if (!IsCurrent(owner))
        {
            return;
        }

        var (prepared, describeFailed) = await PrepareCurrentAsync(owner, owner.Version, BootOnlyPartKinds.None, cancellationToken).ConfigureAwait(false);
        using var lease = await activationGate.EnterAsync(owner.PluginTypeId, cancellationToken).ConfigureAwait(false);
        if (!IsCurrent(owner))
        {
            return;
        }

        var commit = CommitWhileCurrent(owner);
        _ = prepared.Blocks?.Complete([], null, commit);
        _ = prepared.Triggers?.Complete([], null, commit);
        if (prepared.AlertSubscribers is { } subscribers)
        {
            _ = await subscribers.CompleteAsync([], null, commit, cancellationToken).ConfigureAwait(false);
        }

        if (!describeFailed)
        {
            RemoveLate(owner);
        }
    }

    private void MakeCurrent(PooledPartsOwner owner)
    {
        lock (sync)
        {
            current[owner.PluginTypeId] = owner;
            late.TryRemove(owner.PluginTypeId, out _);
        }
    }

    private void RemoveLate(PooledPartsOwner owner)
    {
        lock (sync)
        {
            if (late.TryGetValue(owner.PluginTypeId, out var held) && ReferenceEquals(held, owner))
            {
                late.TryRemove(owner.PluginTypeId, out _);
            }
        }
    }

    private bool IsCurrent(PooledPartsOwner owner)
    {
        lock (sync)
        {
            return IsCurrentLocked(owner);
        }
    }

    private bool IsCurrentLocked(PooledPartsOwner owner) =>
        current.TryGetValue(owner.PluginTypeId, out var held) && ReferenceEquals(held, owner);

    private bool AddLateIfCurrent(PooledPartsOwner owner, Action? whileHeld = null)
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

    private RegistryCommit CommitWhileCurrent(PooledPartsOwner owner) => write =>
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

    private string? SelectionRefusal(PooledPartsOwner owner)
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

    private IReadOnlyList<TriggerTypeDescriptor> DescribedTriggers(PooledPartsOwner owner, IReadOnlyList<TriggerTypeDescriptor> descriptors)
    {
        var accepted = new List<TriggerTypeDescriptor>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled trigger type of '{PluginTypeId}': the description carries a null entry. The plugin's other trigger types are registered.",
                    owner.PluginTypeId);
                continue;
            }

            var triggerTypeId = Cut(descriptor.TriggerTypeId ?? "(no id)");
            if (TextRefusal(TextsOf(descriptor)) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other trigger types are registered.",
                    triggerTypeId, owner.PluginTypeId, textRefusal);
                continue;
            }

            if (descriptor.TriggerTypeId is not { } describedId || !ids.Add(describedId))
            {
                logger.LogError(
                    "Refusing the pooled trigger type '{TriggerTypeId}' of '{PluginTypeId}': the description carries the id twice. The plugin's other trigger types are registered.",
                    triggerTypeId, owner.PluginTypeId);
                continue;
            }

            accepted.Add(descriptor);
        }

        return accepted;
    }

    private IReadOnlyList<string> DescribedAlertSubscribers(PooledPartsOwner owner, IReadOnlyList<AlertSubscriberDescriptor> descriptors)
    {
        var accepted = new List<string>();
        foreach (var descriptor in descriptors)
        {
            if (descriptor is null)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': the description carries a null entry. The plugin's other alert subscribers are registered.",
                    owner.PluginTypeId);
                continue;
            }

            if (descriptor.TypeName is not null && accepted.Contains(descriptor.TypeName, StringComparer.Ordinal))
            {
                logger.LogError(
                    "Refusing the pooled alert subscriber '{TypeName}' of '{PluginTypeId}': the description carries the name twice. The plugin's other alert subscribers are registered.",
                    Cut(descriptor.TypeName), owner.PluginTypeId);
                continue;
            }

            if (TextRefusal([descriptor.TypeName]) is { } textRefusal)
            {
                logger.LogError(
                    "Refusing a pooled alert subscriber of '{PluginTypeId}': {Refusal}. The plugin's other alert subscribers are registered.",
                    owner.PluginTypeId, textRefusal);
                continue;
            }

            if (descriptor.TypeName is not { } typeName)
            {
                continue;
            }

            accepted.Add(typeName);
        }

        return accepted;
    }

    private static string? TextRefusal(BlockTypeDescriptor descriptor) => TextRefusal(TextsOf(descriptor));

    private static string? TextRefusal(IEnumerable<string?> texts)
    {
        foreach (var text in texts)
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

    private static IEnumerable<string?> TextsOf(TriggerTypeDescriptor descriptor)
    {
        yield return descriptor.TriggerTypeId;
        yield return descriptor.DisplayName;
        yield return descriptor.Description;
        foreach (var field in descriptor.ConfigurationSchema)
        {
            if (field is null)
            {
                yield return null;
                continue;
            }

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

            foreach (var option in field.Options ?? [])
            {
                if (option is null)
                {
                    yield return null;
                    continue;
                }

                yield return option.Value;
                yield return option.Label;
            }
        }

        foreach (var field in descriptor.FirePayloadSchema)
        {
            if (field is null)
            {
                yield return null;
                continue;
            }

            yield return field.Name;
            yield return field.Type;
            yield return field.Description;
        }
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
            if (field is null)
            {
                yield return null;
                continue;
            }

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
            if (parameter is null)
            {
                yield return null;
                continue;
            }

            yield return parameter.Name;
            foreach (var constraint in parameter.Constraints)
            {
                yield return constraint;
            }
        }

        foreach (var canvas in descriptor.SubCanvases)
        {
            if (canvas is null)
            {
                yield return null;
                continue;
            }

            yield return canvas.Name;
            foreach (var text in canvas.Inputs.Concat(canvas.Outputs).SelectMany(TextsOf))
            {
                yield return text;
            }
        }
    }

    private static IEnumerable<string?> TextsOf(BlockPortDescriptor? port)
    {
        if (port is null)
        {
            yield return null;
            yield break;
        }

        yield return port.Name;
        yield return port.DisplayName;
        yield return port.Type;
        foreach (var allowed in port.AllowedValues ?? [])
        {
            yield return allowed;
        }

        foreach (var variable in port.ScopeVariables)
        {
            if (variable is null)
            {
                yield return null;
                continue;
            }

            yield return variable.Name;
            yield return variable.Type;
        }
    }

    private static string? SharedPortName(BlockTypeDescriptor descriptor) =>
        descriptor.Inputs
            .Where(input => input is not null)
            .Select(input => input.Name)
            .FirstOrDefault(name => descriptor.Outputs.Any(output => output is not null && string.Equals(output.Name, name, StringComparison.Ordinal)));

    private static async Task WaitForLossAsync(PoolReplica replica, CancellationToken cancellationToken)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = replica.Lost.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
