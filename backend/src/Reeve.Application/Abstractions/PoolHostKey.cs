namespace Reeve.Application.Abstractions;

public static class PoolHostKey
{
    public const string Kind = "plugin-pool-host";

    public static readonly TimeSpan OwnerWait = TimeSpan.FromSeconds(2);

    public static OwnerKey Of(string poolId) => new(Kind, poolId);
}
