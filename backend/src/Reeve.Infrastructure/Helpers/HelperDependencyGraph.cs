using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Locks;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperDependencyGraph
{
    private readonly Dictionary<Guid, string> _labels = [];
    private readonly Dictionary<string, Guid> _standalone = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, HashSet<string>> _dependencies = [];
    private readonly Dictionary<string, IReadOnlyCollection<string>> _edges = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<Guid, string> _deviceNames;

    private HelperDependencyGraph(IReadOnlyDictionary<Guid, string> deviceNames)
    {
        _deviceNames = deviceNames;
    }

    public IReadOnlyList<HelperCycleComponent> FindCycles()
        => HelperCycleDetector.FindCycles(_edges)
            .Select(nodes => nodes.Select(Guid.Parse).ToArray())
            .Select(ids => new HelperCycleComponent(
                [.. ids.Select(id => _labels[id]).Order(StringComparer.Ordinal)],
                ids.ToHashSet()))
            .ToArray();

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
        var graph = new HelperDependencyGraph(deviceNames);
        foreach (var helper in helpers)
            graph.Add(helper.Id, helper.Name, helper.AttachedDeviceId);

        foreach (var row in rows)
        {
            if (!graph._dependencies.TryGetValue(row.HelperId, out var dependencies))
                graph._dependencies[row.HelperId] = dependencies = new(StringComparer.Ordinal);
            dependencies.Add(row.DependencyKey);
        }

        graph.RebuildEdges();

        return graph;
    }

    public static bool IsRelational(ReeveDbContext dbContext)
        => dbContext.Database.ProviderName != "Microsoft.EntityFrameworkCore.InMemory";

    public IReadOnlyList<Guid> ReadersOf(Guid helperId)
    {
        var target = NodeOf(helperId);
        return _labels.Keys
            .Where(id => id != helperId && _edges[NodeOf(id)].Contains(target))
            .ToList();
    }

    public void Check(Guid helperId, IReadOnlySet<string> proposedDeps, (string Name, Guid? AttachedDeviceId)? added = null)
    {
        if (!_labels.ContainsKey(helperId))
        {
            var (name, deviceId) = added ?? throw new HelperNotFoundDomainException($"Helper '{helperId}' not found.");
            Add(helperId, name, deviceId);
        }

        _dependencies[helperId] = new HashSet<string>(proposedDeps, StringComparer.Ordinal);
        RebuildEdges();

        if (HelperCycleDetector.TryFindCycle(NodeOf(helperId), _edges, out var nodes))
        {
            string[] path = [.. nodes.Select(node => _labels[Guid.Parse(node)])];
            throw new HelperCycleDetectedException($"Helper cycle detected: {string.Join(" -> ", path)}", path);
        }
    }

    private static string NodeOf(Guid helperId) => helperId.ToString("N");

    private void Add(Guid id, string name, Guid? deviceId)
    {
        _labels[id] = deviceId is { } owner && _deviceNames.TryGetValue(owner, out var deviceName)
            ? $"helper:{deviceName}:{name}"
            : $"helper:{name}";
        if (deviceId is null)
            _standalone[name] = id;
    }

    private void RebuildEdges()
    {
        _edges.Clear();
        foreach (var id in _labels.Keys)
        {
            _edges[NodeOf(id)] = _dependencies.TryGetValue(id, out var keys)
                ? keys.Select(Resolve).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
        }
    }

    private string? Resolve(string dependencyKey)
    {
        if (HelperReference.Of(dependencyKey) is not HelperReference.Helper helper)
            return null;
        if (_standalone.TryGetValue(helper.Segment, out var named))
            return NodeOf(named);

        return HelperIdSegment.Of(helper.Segment) is { } id && _labels.ContainsKey(id) ? NodeOf(id) : null;
    }
}

internal sealed record HelperCycleComponent(IReadOnlyList<string> NodeKeys, IReadOnlySet<Guid> HelperIds)
{
    public string Signature => string.Join("|", HelperIds.Order());
}
