using Orleans;
using Orleans.Runtime;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public interface IPoolMembershipWatch
{
    void Observed(string poolId, MembershipTableData table);
}

internal static class GatewayLoss
{
    public static IReadOnlyDictionary<SiloAddress, SiloStatus> StatusesOf(MembershipTableData table) =>
        table.Members.ToDictionary(member => member.Item1.SiloAddress, member => member.Item1.Status);

    public static bool Between(IReadOnlyDictionary<SiloAddress, SiloStatus> previous, IReadOnlyDictionary<SiloAddress, SiloStatus> current) =>
        previous.Any(silo => silo.Value != SiloStatus.Dead && (!current.TryGetValue(silo.Key, out var status) || status == SiloStatus.Dead));
}
