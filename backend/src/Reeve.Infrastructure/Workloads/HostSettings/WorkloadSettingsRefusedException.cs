namespace Reeve.Infrastructure.Workloads.HostSettings;

public sealed class WorkloadSettingsRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
