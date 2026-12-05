using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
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
    string? Refusal)
{
    public IReadOnlyList<string> Refused { get; init; } = [];
}

internal sealed record PreparedPooledParts(NativeBlockSwap? Blocks, PooledTriggerSwap? Triggers, NativeAlertSubscriberSwap? AlertSubscribers);

internal sealed class PooledPartsRegistrar : IPooledPartsBoot
{
    private readonly IPluginAssemblyPaths assemblyPaths;
    private readonly IWorkflowTypeRegistry typeRegistry;
    private readonly WorkflowBlockRegistry blockRegistry;
    private readonly TriggerPluginRegistry triggerRegistry;
    private readonly AutomationTriggerReloader triggerReloader;
    private readonly NativeBootLedger ledger;
    private readonly PluginRuntimeRecords records;
    private readonly ISafeModeState safeMode;
    private readonly PooledTriggerServices triggerServices;
    private readonly Repairs.IAlertSubscriberSlots alertSlots;
    private readonly PluginTypeActivationGate activationGate;
    private readonly ILogger<PooledPartsRegistrar> logger;
    private readonly IReadOnlyList<PooledPartsOwner> bootOwners;
    private readonly Lock sync = new();
    private readonly Dictionary<string, PooledPartsOwner> current = new(StringComparer.OrdinalIgnoreCase);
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
        Repairs.IAlertSubscriberSlots alertSlots,
        PluginTypeActivationGate activationGate,
        ILogger<PooledPartsRegistrar> logger,
        IReadOnlyList<PooledPartsOwner> bootOwners)
    {
        this.assemblyPaths = assemblyPaths;
        this.typeRegistry = typeRegistry;
        this.blockRegistry = blockRegistry;
        this.triggerRegistry = triggerRegistry;
        this.triggerReloader = triggerReloader;
        this.ledger = ledger;
        this.records = records;
        this.safeMode = safeMode;
        this.triggerServices = triggerServices;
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

        var parts = owner.Declared.Parts;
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
                logger.LogError(
                    "Refusing the pooled block '{BlockTypeId}' of '{PluginTypeId}': {Refusal}. The plugin's other blocks load.",
                    blockTypeId, owner.PluginTypeId, Cut(exception.Message));
                refused.Add(blockTypeId);
            }
        }

        return new PooledParts(factories, triggers, alertSubscribers, null) { Refused = refused };
    }

    public PreparedPooledParts Prepare(PooledPartsOwner owner, string? version)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var described = Describe(owner);
        if (described.Refusal is { } refusal)
        {
            return RefusedParts(owner, version, refusal);
        }

        var blocks = NativeBlockSwap.PreparePooled(
            owner.PluginTypeId, version, described.Blocks, described.Refused, BootOnlyPartKinds.None, blockRegistry, ledger, records, logger);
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

    internal void Withdraw(PooledTypeRefusal refusal) =>
        _ = WithdrawAsync(refusal.PluginTypeId, refusal.Version, refusal.AssemblyPath, PoolCallLimits.CutMessage($"{refusal.Problem} ({refusal.Code})")!);

    public RegistryCommit CommitForgetting(string pluginTypeId, RegistryCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return write => commit(() =>
        {
            Forget(pluginTypeId);
            write();
        });
    }

    internal PooledPartsOwner? CurrentOf(string pluginTypeId)
    {
        lock (sync)
        {
            return current.GetValueOrDefault(pluginTypeId);
        }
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
            NativeBlockSwap.PooledRefusal(owner.PluginTypeId, version, refusal, BootOnlyPartKinds.None, blockRegistry, ledger, records, logger, retiresOwnedBlocks: true),
            triggerRegistry.OwnedBy(owner.PluginTypeId).Count == 0
                ? null
                : new PooledTriggerSwap(owner.PluginTypeId, version, [], triggerRegistry, triggerReloader, logger),
            PrepareSubscribers(owner, version, [], refusal));

    private NativeAlertSubscriberSwap? PrepareSubscribers(
        PooledPartsOwner owner, string? version, IReadOnlyList<string> names, string? refusal = null) =>
        NativeAlertSubscriberSwap.PreparePooled(
            owner.PluginTypeId,
            version,
            [.. names.Select(name => new PluginAlertSubscriberType(typeof(PooledAlertSubscriber), owner.PluginTypeId, owner.RequestedFallback) { Name = name, Pooled = owner })],
            BootOnlyPartKinds.None,
            alertSlots,
            ledger,
            records,
            logger,
            refusal);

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
}
