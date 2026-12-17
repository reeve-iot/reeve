namespace Reeve.PluginHost.Grains.Supervision;

public static class SupervisorTimings
{
    public static readonly TimeSpan EnsureInterval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan LifecycleBudget = TimeSpan.FromMinutes(2);

    public const string LifecycleCeiling = "00:03:00";
}
