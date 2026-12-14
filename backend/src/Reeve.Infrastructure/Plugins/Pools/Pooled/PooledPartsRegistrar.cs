using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Workloads.Abstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal sealed record PreparedPooledParts(NativeBlockSwap? Blocks, PooledTriggerSwap? Triggers, NativeAlertSubscriberSwap? AlertSubscribers);

internal sealed class PooledPartsRegistrar : IPooledPartsBoot
{
    private readonly IPluginAssemblyPaths assemblyPaths;
    private readonly PooledPartsDescriber describer;
    private readonly WorkflowBlockRegistry blockRegistry;
    private readonly TriggerPluginRegistry triggerRegistry;
    private readonly AutomationTriggerReloader triggerReloader;
    private readonly NativeBootLedger ledger;
    private readonly PluginRuntimeRecords records;
    private readonly ISafeModeState safeMode;
    private readonly PooledTriggerServices triggerServices;
    private readonly IPoolAssignments assignments;
    private readonly Repairs.IAlertSubscriberSlots alertSlots;
    private readonly PluginTypeActivationGate activationGate;
    private readonly ILogger<PooledPartsRegistrar> logger;
    private readonly IReadOnlyList<PooledPartsOwner> bootOwners;
    private readonly Lock sync = new();
    [SingleNodeState("The parts of each pooled type this process registered in its own registries. A peer replica registers into its own registries, and a restarted process starts with none and registers them again from the catalogue at boot.")]
    private readonly Dictionary<string, PooledPartsOwner> current = new(StringComparer.OrdinalIgnoreCase);
    [SingleNodeState("The last withdrawal of each type's parts that this process started, kept so that a caller can await it. A peer replica withdraws from its own registries, and a restarted process has none.")]
    private readonly Dictionary<string, Task> withdrawals = new(StringComparer.OrdinalIgnoreCase);

    public PooledPartsRegistrar(
        IPluginAssemblyPaths assemblyPaths,
        IWorkflowTypeRegistry typeRegistry,
        WorkflowBlockRegistry blockRegistry,
        TriggerPluginRegistry triggerRegistry,
        AutomationTriggerReloader triggerReloader,
        NativeBootLedger ledger,
        PluginRuntimeRecords records,
        ISafeModeState safeMode,
        PooledTriggerServices triggerServices,
        IPoolAssignments assignments,
        Repairs.IAlertSubscriberSlots alertSlots,
        PluginTypeActivationGate activationGate,
        ILogger<PooledPartsRegistrar> logger,
        IReadOnlyList<PooledPartsOwner> bootOwners)
    {
        this.assemblyPaths = assemblyPaths;
        describer = new PooledPartsDescriber(typeRegistry, logger);
        this.blockRegistry = blockRegistry;
        this.triggerRegistry = triggerRegistry;
        this.triggerReloader = triggerReloader;
        this.ledger = ledger;
        this.records = records;
        this.safeMode = safeMode;
        this.triggerServices = triggerServices;
        this.assignments = assignments;
        this.alertSlots = alertSlots;
        this.activationGate = activationGate;
        this.logger = logger;
        this.bootOwners = bootOwners;
        foreach (var owner in bootOwners)
        {
            current[owner.PluginTypeId] = owner;
        }
    }

    public PooledParts Describe(PooledPartsOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (SelectionRefusal(owner) is { } selectionRefusal)
        {
            logger.LogError(
                "The workflow blocks, trigger types and alert subscribers of the pooled plugin type '{PluginTypeId}' are not registered: {Refusal}.",
                owner.PluginTypeId, selectionRefusal);
            return new PooledParts([], [], [], selectionRefusal);
        }

        return describer.Describe(owner);
    }

    public PreparedPooledParts Prepare(PooledPartsOwner owner, string? version)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var described = Describe(owner);
        if (described.Refusal is { } refusal)
        {
            return RefusedParts(owner, version, refusal);
        }

        var blocks = NativeBlockSwap.Prepare(
            owner.PluginTypeId, version, described.Blocks, described.Refused, blockRegistry, ledger, records, logger);
        var subscribers = PrepareSubscribers(owner, version, described.AlertSubscribers);
        var triggerFactories = described.Triggers
            .Select(descriptor => new PooledTriggerFactory(owner, descriptor, triggerServices))
            .ToArray();
        var triggers = triggerFactories.Length == 0 && triggerRegistry.OwnedBy(owner.PluginTypeId).Count == 0
            ? null
            : new PooledTriggerSwap(owner.PluginTypeId, version, triggerFactories, triggerRegistry, triggerReloader, logger);
        return new PreparedPooledParts(blocks, triggers, subscribers);
    }

    public RegistryCommit CommitMakingCurrent(PooledPartsOwner owner, RegistryCommit commit)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(commit);
        return write => commit(() =>
        {
            lock (sync)
            {
                current[owner.PluginTypeId] = owner;
            }

            write();
        });
    }

    public RegistryCommit CommitWhileCurrent(PooledPartsOwner owner, RegistryCommit commit)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(commit);
        return write =>
        {
            var written = false;
            var committed = commit(() =>
            {
                if (!ReferenceEquals(CurrentOf(owner.PluginTypeId), owner))
                {
                    return;
                }

                write();
                written = true;
            });
            return committed && written;
        };
    }

    public Task WithdrawAsync(string pluginTypeId, string? version, string assemblyPath, string reason)
    {
        ArgumentNullException.ThrowIfNull(pluginTypeId);
        ArgumentNullException.ThrowIfNull(assemblyPath);
        ArgumentNullException.ThrowIfNull(reason);
        var withdrawal = CurrentOf(pluginTypeId) is { } owner && IsOwner(owner, version, assemblyPath)
            ? WithdrawOwnerAsync(owner, version, assemblyPath, reason)
            : Task.CompletedTask;
        lock (sync)
        {
            withdrawals[pluginTypeId] = withdrawal;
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
        if (!string.Equals(assignments.PoolOf(refusal.PluginTypeId), refusal.PoolId, StringComparison.Ordinal))
        {
            return;
        }

        _ = WithdrawAsync(refusal.PluginTypeId, refusal.Version, refusal.AssemblyPath, PoolCallLimits.CutMessage(refusal.Problem));
    }

    public RegistryCommit CommitForgetting(string pluginTypeId, RegistryCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return write => commit(() =>
        {
            Forget(pluginTypeId);
            write();
        });
    }

    public IReadOnlyCollection<string> CurrentAssemblyPaths()
    {
        lock (sync)
        {
            return [.. current.Values.Select(owner => owner.AssemblyPath)];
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

    internal string? DeclaredTriggerOwnerOf(string triggerTypeId)
    {
        lock (sync)
        {
            foreach (var owner in current.Values)
            {
                if (owner.Declared.Parts.Triggers.Any(declared =>
                        declared is not null && string.Equals(declared.TriggerTypeId, triggerTypeId, StringComparison.OrdinalIgnoreCase)))
                {
                    return owner.PluginTypeId;
                }
            }
        }

        return null;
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
        }
    }

    public async Task RegisterBootAsync(CancellationToken cancellationToken)
    {
        if (safeMode.IsActive)
        {
            return;
        }

        foreach (var owner in bootOwners)
        {
            try
            {
                var prepared = Prepare(owner, owner.Version);
                _ = prepared.Blocks?.Complete([], null, RegistryCommits.Immediate);
                _ = prepared.Triggers?.Complete([], null, RegistryCommits.Immediate);
                if (prepared.AlertSubscribers is { } subscribers)
                {
                    _ = await subscribers.CompleteAsync([], null, RegistryCommits.Immediate, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var reason = $"the parts could not be registered: {Cut(exception.Message)}";
                logger.LogError(
                    "The workflow blocks, trigger types and alert subscribers of the pooled plugin type '{PluginTypeId}' are not registered: {Reason}.",
                    owner.PluginTypeId, reason);
                records.RecordBlocks(owner.PluginTypeId, BlockSwapOutcome.NotSwapped(owner.Version, reason));
            }
        }
    }

    private static bool IsOwner(PooledPartsOwner owner, string? version, string assemblyPath) =>
        string.Equals(owner.Version, version, StringComparison.Ordinal) && SamePath(owner.AssemblyPath, assemblyPath);

    private async Task WithdrawOwnerAsync(PooledPartsOwner owner, string? version, string assemblyPath, string reason)
    {
        try
        {
            using var exclusive = await activationGate.EnterAsync(owner.PluginTypeId, CancellationToken.None).ConfigureAwait(false);
            if (!ReferenceEquals(CurrentOf(owner.PluginTypeId), owner) || !IsOwner(owner, version, assemblyPath))
            {
                return;
            }

            var prepared = RefusedParts(owner, version, reason);
            var commit = CommitWhileCurrent(owner, RegistryCommits.Immediate);
            _ = prepared.Blocks?.Complete([], null, commit);
            _ = prepared.Triggers?.Complete([], null, commit);
            if (prepared.AlertSubscribers is { } subscribers)
            {
                _ = await subscribers.CompleteAsync([], null, commit, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "The workflow blocks, trigger types and alert subscribers of the refused plugin type '{PluginTypeId}' could not be withdrawn.",
                owner.PluginTypeId);
        }
    }

    private PreparedPooledParts RefusedParts(PooledPartsOwner owner, string? version, string refusal) =>
        new(
            NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, refusal, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true),
            triggerRegistry.OwnedBy(owner.PluginTypeId).Count == 0
                ? null
                : new PooledTriggerSwap(owner.PluginTypeId, version, [], triggerRegistry, triggerReloader, logger),
            PrepareSubscribers(owner, version, [], refusal));

    private NativeAlertSubscriberSwap? PrepareSubscribers(
        PooledPartsOwner owner, string? version, IReadOnlyList<string> names, string? refusal = null) =>
        NativeAlertSubscriberSwap.Prepare(
            owner.PluginTypeId,
            version,
            [.. names.Select(name => new PluginAlertSubscriberType(typeof(PooledAlertSubscriber), owner.PluginTypeId, owner.RequestedFallback) { Name = name, Pooled = owner })],
            alertSlots,
            ledger,
            records,
            logger,
            refusal);

    private static string Cut(string text) => PoolCallLimits.CutMessage(text);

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
}
