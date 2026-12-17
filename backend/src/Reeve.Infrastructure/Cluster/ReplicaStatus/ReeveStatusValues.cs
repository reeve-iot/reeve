using System.Text.Json;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed record ReeveStatusValues
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public required Guid ProcessId { get; init; }

    public required DateTimeOffset ProcessStartedAtUtc { get; init; }

    public required bool SafeMode { get; init; }

    public string? SafeModeReason { get; init; }

    public required bool PluginFaultsKnown { get; init; }

    public required IReadOnlyList<FaultedPluginStatus> FaultedPlugins { get; init; }

    public required IReadOnlyList<SecretWaitStatus> PluginsWaitingForSecret { get; init; }

    public required bool SecretProvidersKnown { get; init; }

    public required IReadOnlyList<SecretProviderStatus> SecretProviders { get; init; }

    public int? UnresolvedSecretReferences { get; init; }

    public DateTimeOffset? UnresolvedSecretReferencesScannedAtUtc { get; init; }

    public required IReadOnlyList<string> HeldUnitKinds { get; init; }

    public IReadOnlyList<PluginInstanceHealthStatus>? PluginHealth { get; init; }

    public IReadOnlyList<ManagedConfigurationError>? ManagedConfigurationErrors { get; init; }

    public IReadOnlyList<DeclaredSnapshotStatus>? DeclaredSnapshots { get; init; }

    public IReadOnlyList<ManagedConfigurationError>? ManagedConfigurationAwaitingRestart { get; init; }

    public IReadOnlyList<PoolNotConnectedStatus>? PoolsNotConnected { get; init; }

    public IReadOnlyList<HostedPoolStatus>? HostedPools { get; init; }

    public IReadOnlyList<PoolClientFaultStatus>? PoolClientFaults { get; init; }

    public IReadOnlyDictionary<string, object?> ToSectionValues() =>
        JsonSerializer.SerializeToElement(this, Json).EnumerateObject()
            .ToDictionary(property => property.Name, property => (object?)property.Value.Clone(), StringComparer.Ordinal);

    public static ReeveStatusValues? Parse(JsonElement values)
    {
        try
        {
            return values.Deserialize<ReeveStatusValues>(Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public ReplicaStatusReport ToReport(string replicaId, string buildVersion, DateTimeOffset reportedAtUtc) =>
        new(replicaId, buildVersion, ProcessStartedAtUtc, SafeMode, SafeModeReason, PluginFaultsKnown, FaultedPlugins,
            PluginsWaitingForSecret, SecretProvidersKnown, SecretProviders, UnresolvedSecretReferences,
            UnresolvedSecretReferencesScannedAtUtc, reportedAtUtc, HeldUnitKinds, ProcessId, PluginHealth, ManagedConfigurationErrors,
            DeclaredSnapshots, ManagedConfigurationAwaitingRestart, PoolsNotConnected, HostedPools, PoolClientFaults);
}
