namespace Reeve.PluginHost.Protocol;

public static class PoolDeadlines
{
    public static readonly TimeSpan Call = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Teardown = TimeSpan.FromSeconds(25);

    public static readonly TimeSpan ShutdownTeardown = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ExitBound = TimeSpan.FromSeconds(25);

    public static readonly TimeSpan ScopeCloseWait = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan Health = TimeSpan.FromSeconds(2);
}
