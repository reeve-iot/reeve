namespace Reeve.Infrastructure.Configuration;

public sealed class MatterBridgeWorkloadTokenOptions
{
    public const string SectionName = "MatterBridge";

    public string? WorkloadToken { get; init; }
}
