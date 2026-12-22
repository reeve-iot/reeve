namespace Reeve.Infrastructure.Automations.Triggers;

public static class CameraMotionEdge
{
    public const string Started = "started";
    public const string Stopped = "stopped";

    public static bool IsStarted(string? edge) => string.Equals(edge?.Trim(), Started, StringComparison.OrdinalIgnoreCase);

    public static bool IsStopped(string? edge) => string.Equals(edge?.Trim(), Stopped, StringComparison.OrdinalIgnoreCase);
}
