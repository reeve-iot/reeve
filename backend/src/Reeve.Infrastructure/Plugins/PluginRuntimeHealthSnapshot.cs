using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Plugins;

public sealed record PluginRuntimeHealthSnapshot(
    PluginHealthStatus CurrentHealth,
    string? HealthMessage,
    DateTimeOffset? LastStartedAtUtc,
    int RestartCount,
    string? FaultedReason,
    string? AssemblyPath,
    string? PluginTypeId,
    bool WaitingForSecret = false,
    string? SecretWaitReason = null);
