namespace Reeve.Api.Realtime;

public static class BabyMonitorHubGroups
{
    public static string ForUser(Guid userId) => $"babymonitor:{userId:N}";
}
