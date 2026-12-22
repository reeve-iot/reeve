using System.Collections.Frozen;
using System.Collections.Immutable;
using Reeve.Domain.Entities;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins.Cluster;

public sealed record PluginGrantRow(
    Guid RepositoryId, ImmutableArray<string> Codes, ImmutableArray<string> DeviceTypes, ImmutableArray<string> Hosts)
{
    public bool Matches(PluginGrantRow other) =>
        RepositoryId == other.RepositoryId
        && Codes.SequenceEqual(other.Codes) && DeviceTypes.SequenceEqual(other.DeviceTypes) && Hosts.SequenceEqual(other.Hosts);
}

public sealed class PluginGrantTypeState(FrozenDictionary<Guid, PluginGrantRow> byRepository)
{
    public FrozenDictionary<Guid, PluginGrantRow> ByRepository => byRepository;

    public static readonly PluginGrantTypeState None = new(FrozenDictionary<Guid, PluginGrantRow>.Empty);

    public bool Matches(PluginGrantTypeState other) =>
        byRepository.Count == other.ByRepository.Count
        && byRepository.All(pair => other.ByRepository.TryGetValue(pair.Key, out var row) && pair.Value.Matches(row));
}

public sealed class PluginGrantState(FrozenDictionary<string, PluginGrantTypeState> types)
{
    public FrozenDictionary<string, PluginGrantTypeState> Types => types;

    public static string Fold(string pluginTypeId) => pluginTypeId.Trim().ToLowerInvariant();

    public PluginGrantTypeState KeyState(string pluginTypeId) => types.GetValueOrDefault(Fold(pluginTypeId)) ?? PluginGrantTypeState.None;

    public static PluginGrantState Build(IReadOnlyList<PluginGrant> grants, PluginGrantState? previous)
    {
        var built = new Dictionary<string, PluginGrantTypeState>(StringComparer.Ordinal);
        foreach (var byType in grants.GroupBy(grant => Fold(grant.PluginTypeId)))
        {
            var rows = new Dictionary<Guid, PluginGrantRow>();
            foreach (var byRepository in byType.GroupBy(grant => grant.RepositoryId))
            {
                if (DeploymentGrantPrecedence.ForSource(byRepository, byRepository.Key, byType.Key) is not { } winner)
                    continue;
                rows[byRepository.Key] = new PluginGrantRow(
                    winner.RepositoryId, [.. winner.GrantedCodes()], [.. winner.GrantedDeviceTypes()], [.. winner.GrantedHosts()]);
            }

            if (rows.Count == 0)
                continue;

            var state = new PluginGrantTypeState(rows.ToFrozenDictionary());
            built[byType.Key] = previous is not null && previous.Types.TryGetValue(byType.Key, out var old) && old.Matches(state) ? old : state;
        }

        return previous is not null && previous.Types.Count == built.Count
            && built.All(type => ReferenceEquals(previous.Types.GetValueOrDefault(type.Key), type.Value))
            ? previous
            : new PluginGrantState(built.ToFrozenDictionary(StringComparer.Ordinal));
    }

    public StoredGrant? Lookup(Guid repositoryId, string pluginTypeId) =>
        types.GetValueOrDefault(Fold(pluginTypeId))?.ByRepository.GetValueOrDefault(repositoryId) is { } row
            ? (row.Codes, row.DeviceTypes, row.Hosts)
            : null;
}
