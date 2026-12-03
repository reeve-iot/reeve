namespace Reeve.PluginHost.Facade;

internal static class PoolLeaseLimits
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan CheckDeadline = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan HolderCallDeadline = TimeSpan.FromSeconds(45);
}
