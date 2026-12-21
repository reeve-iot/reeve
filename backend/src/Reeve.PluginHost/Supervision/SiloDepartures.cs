using Orleans.Runtime;

namespace Reeve.PluginHost.Supervision;

internal static class SiloDepartures
{
    public static bool Between(ClusterMembershipSnapshot previous, ClusterMembershipSnapshot current) =>
        current.Members.Values.Any(member => member.Status == SiloStatus.Dead && previous.Members.GetValueOrDefault(member.SiloAddress)?.Status != SiloStatus.Dead)
        || previous.Members.Values.Any(member => member.Status != SiloStatus.Dead && !current.Members.ContainsKey(member.SiloAddress));
}
