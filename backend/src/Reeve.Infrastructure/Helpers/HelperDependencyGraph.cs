using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperDependencyGraph
{
    private readonly Dictionary<string, IReadOnlyCollection<string>> _edges = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _nodeKeyByHelperId = new();
    private readonly Dictionary<string, HashSet<Guid>> _helperIdsByNodeKey = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Guid?> _attachedDeviceByHelperId = [];
    private readonly Dictionary<Guid, HashSet<string>> _rawDependenciesByHelperId = [];

    private HelperDependencyGraph()
    {
    }

    public IReadOnlyDictionary<Guid, IReadOnlyCollection<string>> DependenciesByHelper { get; private set; }
        = new Dictionary<Guid, IReadOnlyCollection<string>>();

    public IReadOnlyList<HelperCycleComponent> FindCycles()
        => HelperCycleDetector.FindCycles(_edges)
            .Select(nodes => new HelperCycleComponent(
                nodes,
                nodes.SelectMany(node => _helperIdsByNodeKey.GetValueOrDefault(node) ?? []).ToHashSet()))
            .ToArray();

    public void CheckDeviceRename(Guid deviceId, string newFriendlyName, bool rejectNewCycles = true)
    {
        var prior = _nodeKeyByHelperId
            .Where(pair => _attachedDeviceByHelperId.GetValueOrDefault(pair.Key) == deviceId)
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        if (prior.Count == 0 || prior.Values.All(key => StringComparer.Ordinal.Equals(
                key, NodeKey(key[(key.LastIndexOf(':') + 1)..], newFriendlyName))))
            return;

        var before = FindCycles();

        foreach (var helperId in prior.Keys)
        {
            var slug = prior[helperId][(prior[helperId].LastIndexOf(':') + 1)..];
            _nodeKeyByHelperId[helperId] = NodeKey(slug, newFriendlyName);
        }

        RebuildNodeOwnersAndEdges();
        var after = FindCycles();
        var cycle = rejectNewCycles ? FindNewCycle(before, after) : null;
        if (cycle is null)
            return;

        foreach (var (helperId, nodeKey) in prior)
            _nodeKeyByHelperId[helperId] = nodeKey;
        RebuildNodeOwnersAndEdges();
        throw new HelperCycleDetectedException(
            $"Helper cycle detected: {string.Join(" -> ", cycle.NodeKeys)}",
            cycle.NodeKeys);
    }

    private static HelperCycleComponent? FindNewCycle(
        IReadOnlyList<HelperCycleComponent> before,
        IReadOnlyList<HelperCycleComponent> after)
    {
        var priorMembers = before.SelectMany(component => component.HelperIds).ToHashSet();
        return after.FirstOrDefault(component =>
            component.HelperIds.Any(id => !priorMembers.Contains(id))
            || before.Count(previous => previous.HelperIds.Overlaps(component.HelperIds)) > 1);
    }

    public static async Task<HelperDependencyGraph> LockAndReadAsync(
        ReeveDbContext dbContext,
        CancellationToken cancellationToken)
    {
        if (IsRelational(dbContext))
        {
            await dbContext.Database.AdvisoryXactLockAsync(
                AdvisoryLockKey.FromRaw(HelperGraphAdvisoryLock.Key), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        return await ReadAsync(dbContext, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<HelperDependencyGraph> ReadAsync(
        ReeveDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var helpers = await dbContext.Helpers
            .AsNoTracking()
            .Select(h => new { h.Id, h.Name, h.AttachedToLogicalDeviceId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var deviceNames = await dbContext.LogicalDevices
            .AsNoTracking()
            .Select(d => new { d.Id, d.FriendlyName })
            .ToDictionaryAsync(d => d.Id, d => d.FriendlyName, cancellationToken)
            .ConfigureAwait(false);

        var rows = await dbContext.HelperExpressionDependencies
            .AsNoTracking()
            .Select(r => new { r.HelperId, r.DependencyKey })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return FromSnapshot(
            helpers.Select(helper => (helper.Id, helper.Name, helper.AttachedToLogicalDeviceId)).ToArray(),
            deviceNames,
            rows.Select(row => (row.HelperId, row.DependencyKey)).ToArray());
    }

    internal static HelperDependencyGraph FromSnapshot(
        IReadOnlyCollection<(Guid Id, string Name, Guid? AttachedDeviceId)> helpers,
        IReadOnlyDictionary<Guid, string> deviceNames,
        IReadOnlyCollection<(Guid HelperId, string DependencyKey)> rows)
    {
        var graph = new HelperDependencyGraph
        {
            DependenciesByHelper = rows
                .GroupBy(row => row.HelperId)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyCollection<string>)group.Select(row => row.DependencyKey)
                        .ToHashSet(StringComparer.Ordinal)),
        };

        foreach (var helper in helpers)
        {
            var nodeKey = NodeKey(
                helper.Name,
                helper.AttachedDeviceId is { } deviceId && deviceNames.TryGetValue(deviceId, out var name)
                    ? name
                    : null);

            graph._nodeKeyByHelperId[helper.Id] = nodeKey;
            graph._attachedDeviceByHelperId[helper.Id] = helper.AttachedDeviceId;
            if (!graph._helperIdsByNodeKey.TryGetValue(nodeKey, out var ownerIds))
                graph._helperIdsByNodeKey[nodeKey] = ownerIds = [];
            ownerIds.Add(helper.Id);
        }

        foreach (var row in rows)
        {
            if (!graph._rawDependenciesByHelperId.TryGetValue(row.HelperId, out var dependencies))
                graph._rawDependenciesByHelperId[row.HelperId] = dependencies = new(StringComparer.Ordinal);
            dependencies.Add(row.DependencyKey);
        }

        graph.RebuildEdges();

        return graph;
    }

    public static string NodeKey(string name, string? deviceFriendlyName)
        => deviceFriendlyName is null ? $"helper:{name}" : $"helper:{deviceFriendlyName}:{name}";

    public static bool IsRelational(ReeveDbContext dbContext)
        => dbContext.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory";

    public string? NodeKeyOf(Guid helperId)
        => _nodeKeyByHelperId.TryGetValue(helperId, out var nodeKey) ? nodeKey : null;

    public IReadOnlyList<Guid> ReadersOf(Guid helperId)
    {
        if (NodeKeyOf(helperId) is not { } target)
            return [];
        return _nodeKeyByHelperId
            .Where(pair => pair.Key != helperId && _edges.TryGetValue(pair.Value, out var reads) && reads.Contains(target))
            .Select(pair => pair.Key)
            .ToList();
    }

    public bool ContainsHelper(Guid helperId) => _nodeKeyByHelperId.ContainsKey(helperId);

    public void Check(Guid helperId, IReadOnlySet<string> proposedDeps, string? newNodeKey = null)
    {
        if (NodeKeyOf(helperId) is not { } ownerKey)
        {
            ownerKey = newNodeKey
                ?? throw new HelperNotFoundDomainException($"Helper '{helperId}' not found.");
            _nodeKeyByHelperId[helperId] = ownerKey;
            if (!_helperIdsByNodeKey.TryGetValue(ownerKey, out var ownerIds))
                _helperIdsByNodeKey[ownerKey] = ownerIds = [];
            ownerIds.Add(helperId);
            _edges.TryAdd(ownerKey, new HashSet<string>(StringComparer.Ordinal));
        }

        var previous = _rawDependenciesByHelperId.GetValueOrDefault(helperId);
        _rawDependenciesByHelperId[helperId] = new HashSet<string>(proposedDeps, StringComparer.Ordinal);
        RebuildEdges();

        if (HelperCycleDetector.TryFindCycle(ownerKey, _edges, out var cyclePath))
        {
            if (previous is null)
                _rawDependenciesByHelperId.Remove(helperId);
            else
                _rawDependenciesByHelperId[helperId] = previous;
            RebuildEdges();
            RefreshDependencySnapshot();

            throw new HelperCycleDetectedException(
                $"Helper cycle detected: {string.Join(" -> ", cyclePath)}",
                cyclePath);
        }

        RefreshDependencySnapshot();
    }

    private void RebuildEdges()
    {
        _edges.Clear();
        foreach (var nodeKey in _helperIdsByNodeKey.Keys)
            _edges[nodeKey] = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (helperId, dependencies) in _rawDependenciesByHelperId)
        {
            if (!_nodeKeyByHelperId.TryGetValue(helperId, out var ownerKey))
                continue;
            foreach (var dependencyKey in dependencies)
            {
                if (Resolve(dependencyKey) is { } targetKey)
                    ((HashSet<string>)_edges[ownerKey]).Add(targetKey);
            }
        }
    }

    private void RebuildNodeOwnersAndEdges()
    {
        _helperIdsByNodeKey.Clear();
        foreach (var (helperId, nodeKey) in _nodeKeyByHelperId)
        {
            if (!_helperIdsByNodeKey.TryGetValue(nodeKey, out var owners))
                _helperIdsByNodeKey[nodeKey] = owners = [];
            owners.Add(helperId);
        }
        RebuildEdges();
    }

    private void RefreshDependencySnapshot()
    {
        DependenciesByHelper = _rawDependenciesByHelperId.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyCollection<string>)pair.Value.ToHashSet(StringComparer.Ordinal));
    }

    private string? Resolve(string dependencyKey)
    {
        if (_helperIdsByNodeKey.ContainsKey(dependencyKey))
            return dependencyKey;

        const string prefix = "helper:";
        if (dependencyKey.StartsWith(prefix, StringComparison.Ordinal)
            && HelperIdSegment.Of(dependencyKey[prefix.Length..]) is { } helperId
            && _nodeKeyByHelperId.TryGetValue(helperId, out var nodeKey))
        {
            return nodeKey;
        }

        return null;
    }
}

internal sealed record HelperCycleComponent(IReadOnlyList<string> NodeKeys, IReadOnlySet<Guid> HelperIds)
{
    public string Signature => string.Join("|", NodeKeys.OrderBy(node => node, StringComparer.Ordinal));
}
