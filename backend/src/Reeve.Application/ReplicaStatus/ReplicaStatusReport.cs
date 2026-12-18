using Reeve.Application.Configuration;

namespace Reeve.Application.ReplicaStatus;

public sealed record FaultedPluginStatus(Guid InstanceId, string PluginTypeId, string Message);

public sealed record PoolNotConnectedStatus(string PoolId, DateTimeOffset? LastSessionEndedAtUtc, int WaitingInstances);

public enum PoolClientFaultKind
{
    NoGateway = 0,
    GatewayUnreachable = 1,
    BuildMismatch = 2,
    MembershipUnreadable = 3,
    ClientNotCreated = 4,
    CertificateRefused = 5,
}

public sealed record PoolClientFaultStatus(
    string PoolId,
    PoolClientFaultKind Kind,
    DateTimeOffset SinceUtc,
    IReadOnlyList<string> Gateways,
    string? Reason = null,
    string? ExpectedBuild = null,
    string? ActualBuild = null);

public interface IPoolClientFaultSource
{
    IReadOnlyList<PoolClientFaultStatus> Current();
}

public sealed record HostedInstanceStatus(
    Guid InstanceId,
    long Incarnation,
    string? PluginTypeId = null,
    IReadOnlyList<string>? Contracts = null,
    string? DiscoveryProviderType = null,
    string? OnboardingKind = null,
    string? OnboardingDisplayName = null,
    string? PluginVersion = null,
    bool? HttpEndpoints = null,
    string? LoadedSha = null,
    string? PendingSha = null);

public sealed record HostedPoolStatus(
    string PoolId, Guid PoolReplicaId, DateTimeOffset SinceUtc, string Build, IReadOnlyList<HostedInstanceStatus> Instances, bool? FeedSubscribed = null);

public sealed record SecretWaitStatus(Guid InstanceId, string Reason);

public sealed record PluginInstanceHealthStatus(Guid InstanceId, string Status, string? Message, string? SupervisorState = null);

public sealed record SecretProviderStatus(string ProviderId, string Status, string? Reason, DateTimeOffset CheckedAtUtc)
{
    public const string Healthy = "healthy";

    public bool IsUnhealthy => !string.Equals(Status, Healthy, StringComparison.OrdinalIgnoreCase);
}

public sealed record UnresolvedSnapshotReference(string Field, string Reference);

public sealed record DeclaredSnapshotStatus(
    string Feature,
    string? Sha,
    string? Error,
    IReadOnlyList<UnresolvedSnapshotReference> UnresolvedReferences)
{
    public const string DeclarationMissing = "declaration missing";
}

public static class DeclaredSnapshotSelection
{
    public static string? MostDeclaredByRunning(
        string feature, IEnumerable<string> running, IReadOnlyDictionary<string, ReplicaStatusReport> reports, string? excluded = null) =>
        MostDeclared(
            running.Select(replica => reports.TryGetValue(replica, out var report)
                ? report.DeclaredSnapshots?.FirstOrDefault(item => string.Equals(item.Feature, feature, StringComparison.Ordinal))?.Sha
                : null),
            excluded);

    public static string? MostDeclared(IEnumerable<string?> shas, string? excluded = null) =>
        shas.OfType<string>()
            .Where(sha => !string.Equals(sha, excluded, StringComparison.Ordinal))
            .GroupBy(sha => sha, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key)
            .FirstOrDefault();
}

public interface IAppliedSnapshotDeclarations
{
    IReadOnlyList<DeclaredSnapshotStatus> Current();
}

public sealed record ReplicaStatusReport(
    string ReplicaId,
    string BuildVersion,
    DateTimeOffset ProcessStartedAtUtc,
    bool SafeMode,
    string? SafeModeReason,
    bool PluginFaultsKnown,
    IReadOnlyList<FaultedPluginStatus> FaultedPlugins,
    IReadOnlyList<SecretWaitStatus> PluginsWaitingForSecret,
    bool SecretProvidersKnown,
    IReadOnlyList<SecretProviderStatus> SecretProviders,
    int? UnresolvedSecretReferences,
    DateTimeOffset? UnresolvedSecretReferencesScannedAtUtc,
    DateTimeOffset ReportedAtUtc,
    IReadOnlyList<string>? HeldUnitKinds,
    Guid? ProcessId = null,
    IReadOnlyList<PluginInstanceHealthStatus>? PluginHealth = null,
    IReadOnlyList<ManagedConfigurationError>? ManagedConfigurationErrors = null,
    IReadOnlyList<DeclaredSnapshotStatus>? DeclaredSnapshots = null,
    IReadOnlyList<ManagedConfigurationError>? ManagedConfigurationAwaitingRestart = null,
    IReadOnlyList<PoolNotConnectedStatus>? PoolsNotConnected = null,
    IReadOnlyList<HostedPoolStatus>? HostedPools = null,
    IReadOnlyList<PoolClientFaultStatus>? PoolClientFaults = null);
