namespace Reeve.PluginHost.Facade;

internal static class PoolLeaseLimits
{
    public static readonly TimeSpan HolderCallDeadline = TimeSpan.FromSeconds(45);
}
