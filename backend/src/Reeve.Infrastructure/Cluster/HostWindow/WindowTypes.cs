using System.Reflection;

namespace Reeve.Infrastructure.Cluster.HostWindow;

public sealed record WindowMember(string ReplicaId, string Version, string State);

public sealed record HostWindowIdentity(string OwnVersion, string? RollFrom, bool JoinsCluster = true)
{
    public const string RollFromMetadataKey = "ReeveRollFrom";

    public static HostWindowIdentity Read(string ownVersion, Assembly host, bool joinsCluster = true)
    {
        var stamped = host.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == RollFromMetadataKey)?.Value;
        return new HostWindowIdentity(ownVersion, string.IsNullOrWhiteSpace(stamped) ? null : stamped.Trim(), joinsCluster);
    }
}

public readonly record struct WindowVerdict(bool Admitted, string? Reason)
{
    public static WindowVerdict Admit => new(true, null);

    public static WindowVerdict Refuse(string reason) => new(false, reason);
}

public sealed class HostWindowRefusedException(string message) : Exception(message)
{
    public const int ExitCode = 76;
}
