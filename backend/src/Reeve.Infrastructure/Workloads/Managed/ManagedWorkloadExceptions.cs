namespace Reeve.Infrastructure.Workloads.Managed;

public sealed class ManagedWorkloadSettingsNotServedException(string feature, string reason)
    : InvalidOperationException($"The managed workload settings '{feature}' are not served on this replica: {reason}")
{
    public const string ErrorCode = "managed_settings_not_served";

    public string Feature { get; } = feature;

    public string Reason { get; } = reason;
}
