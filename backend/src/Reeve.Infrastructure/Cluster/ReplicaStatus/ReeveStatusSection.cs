using Reeve.Application.Bootstrap;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Cluster.ReplicaStatus;

public sealed class ReeveStatusSection(
    ReplicaProcessIdentity process,
    ISafeModeState safeMode,
    IPluginFaultSnapshot plugins,
    PluginStartupState pluginStartup,
    ISecretProviderRegistry providerRegistry,
    SecretProviderHealthSnapshot providerHealth,
    SecretDiagnosticsSnapshot secretDiagnostics,
    HeldUnitKinds heldKinds,
    IManagedConfigurationErrors configurationErrors,
    IAppliedSnapshotDeclarations snapshotDeclarations,
    PoolAbsenceRule poolAbsence,
    LocalHostedPools hostedPools,
    IPoolClientFaultSource poolClientFaults) : IStatusSectionSource
{
    public const string SectionName = "reeve";

    internal const int TextLength = 300;
    internal const int SingleReasonLength = 1000;

    private readonly DateTimeOffset processStartedAt = new(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());

    public string Name => SectionName;

    public async ValueTask<StatusSection> CollectAsync(CancellationToken cancellationToken) =>
        new() { Name = SectionName, Values = (await CollectValuesAsync(cancellationToken).ConfigureAwait(false)).ToSectionValues() };

    internal async Task<ReeveStatusValues> CollectValuesAsync(CancellationToken cancellationToken)
    {
        var health = await plugins.HealthAsync(cancellationToken).ConfigureAwait(false);
        return Collect() with { PluginHealth = health.Select(item => item with { Message = Truncate(item.Message) }).ToArray() };
    }

    internal ReeveStatusValues Collect()
    {
        var waiting = plugins.WaitingForSecret();
        var (faults, poolsNotConnected) = Faults(waiting);
        return new ReeveStatusValues
        {
            ProcessId = process.Local.ProcessId,
            ProcessStartedAtUtc = processStartedAt,
            SafeMode = safeMode.IsActive,
            SafeModeReason = safeMode.IsActive ? Truncate(safeMode.Reason, SingleReasonLength) : null,
            PluginFaultsKnown = pluginStartup.IsSettled,
            FaultedPlugins = faults.Select(fault => fault with { Message = Truncate(fault.Message)! }).ToArray(),
            PoolsNotConnected = poolsNotConnected,
            HostedPools = hostedPools.Current(),
            PoolClientFaults = poolClientFaults.Current().Select(fault => fault with { Reason = Truncate(fault.Reason) }).ToArray(),
            PluginsWaitingForSecret = waiting.Select(wait => wait with { Reason = Truncate(wait.Reason)! }).ToArray(),
            SecretProvidersKnown = providerRegistry.Providers.All(provider => providerHealth.Get(provider.Id) is not null),
            SecretProviders = providerHealth.All()
                .Select(pair => new SecretProviderStatus(pair.Key, pair.Value.Status, Truncate(pair.Value.Reason), pair.Value.CheckedAt))
                .OrderBy(provider => provider.ProviderId, StringComparer.Ordinal).ToArray(),
            UnresolvedSecretReferences = secretDiagnostics.UnresolvedReferenceCount,
            UnresolvedSecretReferencesScannedAtUtc = secretDiagnostics.UnresolvedReferencesAsOf,
            HeldUnitKinds = heldKinds.Snapshot(),
            ManagedConfigurationErrors = configurationErrors.Open
                .Select(error => error with { Reason = Truncate(error.Reason, SingleReasonLength)! }).ToArray(),
            ManagedConfigurationAwaitingRestart = configurationErrors.AwaitingRestart
                .Select(waiting => waiting with { Reason = Truncate(waiting.Reason, SingleReasonLength)! }).ToArray(),
            DeclaredSnapshots = snapshotDeclarations.Current()
                .Select(item => item with { Error = Truncate(item.Error) }).ToArray(),
        };
    }

    private (List<FaultedPluginStatus> Faults, PoolNotConnectedStatus[] PoolsNotConnected) Faults(IReadOnlyList<SecretWaitStatus> waiting)
    {
        var overdue = pluginStartup.OverdueStarts();
        var standing = plugins.StandingFaults();
        var faults = new List<FaultedPluginStatus>();
        var awayPools = new Dictionary<string, (PoolPresence Presence, int Waiting)>(StringComparer.Ordinal);
        foreach (var fault in standing)
        {
            if (!poolAbsence.Carries(fault.PluginTypeId, fault))
                faults.Add(new FaultedPluginStatus(fault.InstanceId, fault.PluginTypeId, fault.Message));
            else if (poolAbsence.Of(fault.PluginTypeId, fault) is { } absence)
                awayPools[absence.PoolId] = (absence.Presence, awayPools.GetValueOrDefault(absence.PoolId).Waiting + 1);
        }

        foreach (var start in overdue)
        {
            if (standing.Any(fault => fault.InstanceId == start.InstanceId) || waiting.Any(wait => wait.InstanceId == start.InstanceId))
                continue;
            faults.Add(new FaultedPluginStatus(start.InstanceId, start.PluginTypeId,
                $"The start has not completed after {(int)start.Waited.TotalSeconds} s."));
        }

        var pools = awayPools
            .Select(pool => new PoolNotConnectedStatus(pool.Key, pool.Value.Presence.EverPublished ? pool.Value.Presence.Since : null, pool.Value.Waiting))
            .OrderBy(pool => pool.PoolId, StringComparer.Ordinal).ToArray();
        return (faults.OrderBy(fault => fault.InstanceId).ToList(), pools);
    }

    private static string? Truncate(string? text, int length = TextLength) =>
        (text is not null && text.Length > length ? text[..length] : text)?.Replace('\0', '\uFFFD');
}
