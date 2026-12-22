using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests;

internal sealed record UnitOwner(string ReplicaId, long Token);

internal static class UnitKinds
{
    public static void Remove(IServiceCollection services, Func<string, bool> which)
    {
        var kinds = services
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<ReeveUnitKind>()
            .Select(kind => kind.Kind)
            .Where(which)
            .ToHashSet(StringComparer.Ordinal);

        var removedFromLibrary = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in services.ToList())
        {
            var instance = descriptor.ImplementationInstance;
            if (instance is ReeveUnitKind registered && kinds.Contains(registered.Kind))
            {
                services.Remove(descriptor);
            }
            else if (instance is not null
                && instance.GetType().Name == "UnitKind"
                && instance.GetType().GetProperty("Kind")?.GetValue(instance) is string libraryKind
                && kinds.Contains(libraryKind))
            {
                services.Remove(descriptor);
                removedFromLibrary.Add(libraryKind);
            }
        }

        if (!removedFromLibrary.SetEquals(kinds))
        {
            throw new InvalidOperationException(
                "The library's record of these unit kinds was not found: " + string.Join(", ", kinds.Except(removedFromLibrary)));
        }
    }

    public static async Task<IServiceProvider> WaitForHolderAsync(IReadOnlyCollection<IServiceProvider> hosts, string kind)
    {
        IServiceProvider? holder = null;
        try
        {
            await Waits.UntilAsync(
                async () =>
                {
                    var owners = await OwnersAsync(hosts.First());
                    holder = owners.TryGetValue(kind, out var owner)
                        ? hosts.SingleOrDefault(host => ReplicaIdOf(host) == owner.ReplicaId)
                        : null;
                    return holder is not null;
                },
                $"one host holds {kind}");
        }
        catch (TimeoutException timeout)
        {
            var owners = (await OwnersAsync(hosts.First())).Select(owner => $"{owner.Key} on {owner.Value.ReplicaId}");
            throw new TimeoutException(
                $"{timeout.Message} Asked hosts: {string.Join(", ", hosts.Select(ReplicaIdOf))}. Owners: {string.Join("; ", owners)}", timeout);
        }

        return holder!;
    }

    public static async Task<IReadOnlyDictionary<string, UnitOwner>> OwnersAsync(IServiceProvider reachable)
    {
        await using var connection = new NpgsqlConnection(
            reachable.GetRequiredService<IConfiguration>().GetConnectionString("PrimaryDatabase"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT o.kind, o.owner_replica, o.token
            FROM reeve_cluster.owned o
            JOIN reeve_cluster.member m ON m.replica_id = o.owner_replica AND m.epoch = o.owner_epoch
            WHERE m.state = 'active' AND m.lease_expires_at > clock_timestamp()
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var owners = new Dictionary<string, UnitOwner>(StringComparer.Ordinal);
        while (await reader.ReadAsync())
        {
            owners.Add(reader.GetString(0), new UnitOwner(reader.GetString(1), reader.GetInt64(2)));
        }

        return owners;
    }

    public static async Task<IReadOnlyList<string>> OwnedByAsync(IServiceProvider host)
    {
        var replicaId = ReplicaIdOf(host);
        return [.. (await OwnersAsync(host)).Where(owner => owner.Value.ReplicaId == replicaId).Select(owner => owner.Key)];
    }

    public static async Task<bool> RunOnAnyOfAsync(IReadOnlyCollection<IServiceProvider> hosts, IEnumerable<string> kinds)
    {
        var replicaIds = hosts.Select(ReplicaIdOf).ToHashSet(StringComparer.Ordinal);
        var owners = await OwnersAsync(hosts.First());
        return kinds.All(kind => owners.TryGetValue(kind, out var owner) && replicaIds.Contains(owner.ReplicaId));
    }

    private static string ReplicaIdOf(IServiceProvider host) =>
        host.GetRequiredService<IOptions<ClusterOptions>>().Value.ReplicaId!;

    public static void NeverRebalance(IWebHostBuilder builder) =>
        builder.UseSetting("Cluster:StabilisationWindow", "1.00:00:00");
}
