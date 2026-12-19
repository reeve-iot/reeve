namespace Reeve.PluginHost.Protocol;

public static class PoolDeadlines
{
    public static readonly TimeSpan Call = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Teardown = TimeSpan.FromSeconds(25);

    public static readonly TimeSpan SessionEndTeardown = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan SessionEndExit = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan SocketClose = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan ScopeCloseWait = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan Health = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan HostSlotAcquire = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan HostSlotRelease = TimeSpan.FromSeconds(3);
}
