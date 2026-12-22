using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Automations;

public sealed record OwnedBlocksReplaced(
    IReadOnlySet<string> Held,
    IReadOnlySet<string> Refused,
    IReadOnlySet<string> Removed);

public sealed class WorkflowBlockRegistry : IWorkflowBlocks
{
    private sealed record Entry(IWorkflowBlockFactory Factory, string? Owner)
    {
        public bool IsOwnedBy(string owner) => string.Equals(Owner, owner, StringComparison.OrdinalIgnoreCase);
    }

    private readonly ConcurrentDictionary<string, Entry> _entries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _writeLock = new();
    private readonly ILogger? _logger;
    private readonly bool _scriptingOn;
    private long _generation;

    public WorkflowBlockRegistry(
        IEnumerable<IWorkflowBlockFactory> factories,
        IEnumerable<IWorkflowBlockRegistration> registrations,
        bool scriptingOn,
        ILogger? logger = null)
    {
        _logger = logger;
        _scriptingOn = scriptingOn;

        foreach (var factory in factories)
        {
            Register(factory, failOnRefusal: factory is not IPluginScopedBlockFactory);
        }

        foreach (var registration in registrations)
        {
            foreach (var factory in registration.GetWorkflowBlockFactories())
            {
                Register(factory, failOnRefusal: factory is not IPluginScopedBlockFactory);
            }
        }
    }

    private void Register(IWorkflowBlockFactory factory, bool failOnRefusal)
    {
        lock (_writeLock)
        {
            if (!IsDescribable(factory, failOnRefusal))
                return;

            var owner = factory is IPluginScopedBlockFactory scoped ? scoped.OwnerPluginTypeId : null;
            if (owner is null && WorkflowScriptingSwitch.IsScriptBlockId(factory.BlockTypeId))
                throw new InvalidOperationException(
                    $"The block id '{factory.BlockTypeId}' is reserved for the plugin type '{WorkflowScriptingSwitch.ScriptPluginTypeId}'; a host block cannot take it.");
            if (owner is not null
                && (IsNotAnActionBlock(factory, owner) || IsReservedForScript(factory, owner) || RefusesShadow(factory, owner, ownerMayOverwrite: false)))
                return;

            _entries[factory.BlockTypeId] = new Entry(factory, owner);
            Interlocked.Increment(ref _generation);
        }
    }

    public OwnedBlocksReplaced ReplaceOwnedBlocks(string ownerPluginTypeId, IReadOnlyCollection<IWorkflowBlockFactory> factories)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerPluginTypeId);
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_writeLock)
        {
            var accepted = new List<IWorkflowBlockFactory>();
            foreach (var factory in factories)
            {
                if (!IsDescribable(factory, failOnRefusal: false)
                    || IsNotAnActionBlock(factory, ownerPluginTypeId)
                    || IsReservedForScript(factory, ownerPluginTypeId)
                    || RefusesShadow(factory, ownerPluginTypeId, ownerMayOverwrite: true))
                {
                    refused.Add(BlockTypeIdOrUnknown(factory));
                    continue;
                }

                accepted.Add(factory);
                held.Add(factory.BlockTypeId);
            }

            try
            {
                foreach (var (blockTypeId, entry) in _entries)
                {
                    if (entry.IsOwnedBy(ownerPluginTypeId) && !held.Contains(blockTypeId) && _entries.TryRemove(blockTypeId, out _))
                        removed.Add(blockTypeId);
                }

                foreach (var factory in accepted)
                    _entries[factory.BlockTypeId] = new Entry(factory, ownerPluginTypeId);
            }
            finally
            {
                if (held.Count > 0 || removed.Count > 0)
                    Interlocked.Increment(ref _generation);
            }
        }

        return new OwnedBlocksReplaced(held, refused, removed);
    }

    public IReadOnlySet<string> RemoveOwnedBlocks(string ownerPluginTypeId, IEnumerable<string> blockTypeIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerPluginTypeId);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        lock (_writeLock)
        {
            foreach (var blockTypeId in blockTypeIds)
            {
                if (_entries.TryGetValue(blockTypeId, out var entry) && entry.IsOwnedBy(ownerPluginTypeId)
                    && _entries.TryRemove(blockTypeId, out _))
                    removed.Add(blockTypeId);
            }

            if (removed.Count > 0)
                Interlocked.Increment(ref _generation);
        }

        return removed;
    }

    private bool IsNotAnActionBlock(IWorkflowBlockFactory factory, string owner)
    {
        if (PluginActionBlock.RefusalOf(factory) is not { } refusal)
            return false;

        _logger?.LogError(
            "Refusing plugin block '{BlockTypeId}' (owner '{Owner}') as not an action block: {Refusal} The plugin's other blocks and types load.",
            factory.BlockTypeId, owner, refusal);
        return true;
    }

    private bool IsReservedForScript(IWorkflowBlockFactory factory, string owner)
    {
        if (!WorkflowScriptingSwitch.IsScriptBlockId(factory.BlockTypeId))
            return false;

        if (!string.Equals(owner, WorkflowScriptingSwitch.ScriptPluginTypeId, StringComparison.Ordinal))
        {
            _logger?.LogWarning(
                "Refusing plugin block '{BlockTypeId}' (owner '{Owner}'): that id is reserved for the C# script block, which only the plugin type '{ScriptPluginTypeId}' may register.",
                factory.BlockTypeId, owner, WorkflowScriptingSwitch.ScriptPluginTypeId);
            return true;
        }

        if (!factory.IsPrivileged)
        {
            _logger?.LogWarning(
                "Refusing plugin block '{BlockTypeId}' (owner '{Owner}'): the C# script block must declare itself privileged, so only an owner who may run scripts can use it.",
                factory.BlockTypeId, owner);
            return true;
        }

        if (!_scriptingOn)
        {
            _logger?.LogWarning(
                "Refusing plugin block '{BlockTypeId}' (owner '{Owner}'): C# scripting is switched off on this deployment (Managed:Capabilities:CSharpScripting).",
                factory.BlockTypeId, owner);
            return true;
        }

        return false;
    }

    private bool RefusesShadow(IWorkflowBlockFactory factory, string owner, bool ownerMayOverwrite)
    {
        if (!_entries.TryGetValue(factory.BlockTypeId, out var incumbent) || (ownerMayOverwrite && incumbent.IsOwnedBy(owner)))
            return false;

        _logger?.LogWarning(
            "Refusing plugin block '{BlockTypeId}' (owner '{Owner}'): a block with that id is already registered; the existing registration wins.",
            factory.BlockTypeId, owner);
        return true;
    }

    private bool IsDescribable(IWorkflowBlockFactory factory, bool failOnRefusal)
    {
        try
        {
            _ = WorkflowBlockDescription.Describe(factory);
            var shape = BlockShape.From(factory);
            if (IsReservedBoundaryId(shape.BlockTypeId))
            {
                _logger?.LogError(
                    "Refusing block '{BlockTypeId}' from '{Owner}': that id is reserved for the library's own WorkflowInput/WorkflowOutput nodes.",
                    shape.BlockTypeId, DeclarerLabelOf(factory));
                return false;
            }

            return true;
        }
        catch (Exception ex) when (!failOnRefusal)
        {
            _logger?.LogError(
                ex,
                "Refusing block '{BlockTypeId}' declared by '{FactoryType}': it cannot be described. Rebuild the plugin against the current SDK; until then the block is absent from the palette and from every run.",
                BlockTypeIdOrUnknown(factory), factory.GetType().FullName);
            return false;
        }
    }

    private static bool IsReservedBoundaryId(string blockTypeId) =>
        string.Equals(blockTypeId, WorkflowGraphHelpers.WorkflowInputBlockTypeId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(blockTypeId, WorkflowGraphHelpers.WorkflowOutputBlockTypeId, StringComparison.OrdinalIgnoreCase);

    private static string DeclarerLabelOf(IWorkflowBlockFactory factory) =>
        factory is IPluginScopedBlockFactory scoped ? scoped.OwnerPluginTypeId : factory.GetType().FullName ?? "<unknown>";

    private static string BlockTypeIdOrUnknown(IWorkflowBlockFactory factory)
    {
        try
        {
            return factory.BlockTypeId;
        }
        catch
        {
            return "<unreadable>";
        }
    }

    public string? OwnerOf(string blockTypeId) =>
        _entries.TryGetValue(blockTypeId, out var entry) ? entry.Owner : null;

    public IReadOnlyCollection<IWorkflowBlockFactory> OwnedBy(string ownerPluginTypeId) =>
        _entries.Values.Where(entry => entry.IsOwnedBy(ownerPluginTypeId)).Select(entry => entry.Factory).ToArray();

    public string Generation => Volatile.Read(ref _generation).ToString(CultureInfo.InvariantCulture);

    public IReadOnlyCollection<IWorkflowBlockFactory> GetAll() => _entries.Values.Select(e => e.Factory).ToArray();

    public IWorkflowBlockFactory? Find(string blockTypeId) =>
        _entries.TryGetValue(blockTypeId, out var entry) ? entry.Factory : null;

    public bool ContainsPrivilegedBlock(IReadOnlySet<string> blockTypeIds) => blockTypeIds.Any(IsPrivileged);

    public bool ContainsPrivilegedBlock(string? definitionJson) =>
        WorkflowDefinitionBlockTypes.Collect(definitionJson)
            .Any(IsPrivileged);

    public IReadOnlySet<string> FindPrivilegedBlockTypeIds(string? definitionJson) =>
        WorkflowDefinitionBlockTypes.Collect(definitionJson)
            .Where(IsPrivileged)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private bool IsPrivileged(string blockTypeId) =>
        WorkflowScriptingSwitch.IsScriptBlockId(blockTypeId) || Find(blockTypeId)?.IsPrivileged == true;
}
