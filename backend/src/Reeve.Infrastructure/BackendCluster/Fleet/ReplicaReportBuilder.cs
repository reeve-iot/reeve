using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.BackendCluster.Fleet;

public sealed class ReplicaReportBuilder(
    IBackendReplicas replicas,
    ReplicaProcessIdentity process,
    IPluginFaultSnapshot plugins,
    PluginStartupState pluginStartup,
    ISecretProviderRegistry providerRegistry,
    SecretProviderHealthSnapshot providerHealth,
    SecretDiagnosticsSnapshot secretDiagnostics,
    IManagedConfigurationErrors configurationErrors,
    IAppliedSnapshotDeclarations snapshotDeclarations,
    PoolAbsenceRule poolAbsence,
    IPoolClientFaultSource poolClientFaults,
    IMediaPlaneSettings mediaPlane,
    TimeProvider time)
{
    internal const int TextLength = 300;
    internal const int SingleReasonLength = 1000;

    private readonly DateTimeOffset processStartedAt = new(System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());

    public async Task<ReplicaStatusReport> BuildAsync(CancellationToken cancellationToken)
    {
        var health = await plugins.HealthAsync(cancellationToken).ConfigureAwait(false);
        var waiting = plugins.WaitingForSecret();
        var plane = mediaPlane.Current;
        return new ReplicaStatusReport(
            ReplicaId: replicas.Self.ReplicaId,
            BuildVersion: replicas.Self.Build,
            ProcessStartedAtUtc: processStartedAt,
            SafeMode: false,
            SafeModeReason: null,
            PluginFaultsKnown: pluginStartup.IsSettled,
            FaultedPlugins: Faults(waiting).Select(fault => fault with { Message = Truncate(fault.Message)! }).ToArray(),
            PluginsWaitingForSecret: waiting.Select(wait => wait with { Reason = Truncate(wait.Reason)! }).ToArray(),
            SecretProvidersKnown: providerRegistry.Providers.All(provider => providerHealth.Get(provider.Id) is not null),
            SecretProviders: providerHealth.All()
                .Select(pair => new SecretProviderStatus(pair.Key, pair.Value.Status, Truncate(pair.Value.Reason), pair.Value.CheckedAt))
                .OrderBy(provider => provider.ProviderId, StringComparer.Ordinal).ToArray(),
            UnresolvedSecretReferences: secretDiagnostics.UnresolvedReferenceCount,
            UnresolvedSecretReferencesScannedAtUtc: secretDiagnostics.UnresolvedReferencesAsOf,
            ReportedAtUtc: time.GetUtcNow(),
            HeldUnitKinds: null,
            ProcessId: process.Local.ProcessId,
            PluginHealth: health.Select(item => item with { Message = Truncate(item.Message) }).ToArray(),
            ManagedConfigurationErrors: Shortened(configurationErrors.Open),
            DeclaredSnapshots: snapshotDeclarations.Current().Select(item => item with { Error = Truncate(item.Error) }).ToArray(),
            ManagedConfigurationAwaitingRestart: Shortened(configurationErrors.AwaitingRestart),
            PoolClientFaults: poolClientFaults.Current().Select(fault => fault with { Reason = Truncate(fault.Reason) }).ToArray(),
            MediaPlaneIngestAddress: plane.ServesIngest ? plane.IngestAddress!.AbsoluteUri : null);
    }

    private static ManagedConfigurationError[] Shortened(IEnumerable<ManagedConfigurationError> errors) =>
        errors.Select(error => error with { Reason = Truncate(error.Reason, SingleReasonLength)! }).ToArray();

    private List<FaultedPluginStatus> Faults(IReadOnlyList<SecretWaitStatus> waiting)
    {
        var overdue = pluginStartup.OverdueStarts();
        var standing = plugins.StandingFaults();
        var faults = new List<FaultedPluginStatus>();
        foreach (var fault in standing)
        {
            if (!poolAbsence.Carries(fault.PluginTypeId, fault))
                faults.Add(new FaultedPluginStatus(fault.InstanceId, fault.PluginTypeId, fault.Message));
        }

        foreach (var start in overdue)
        {
            if (standing.Any(fault => fault.InstanceId == start.InstanceId) || waiting.Any(wait => wait.InstanceId == start.InstanceId))
                continue;
            faults.Add(new FaultedPluginStatus(start.InstanceId, start.PluginTypeId,
                $"The start has not completed after {(int)start.Waited.TotalSeconds} s."));
        }

        return faults.OrderBy(fault => fault.InstanceId).ToList();
    }

    private static string? Truncate(string? text, int length = TextLength) =>
        (text is not null && text.Length > length ? text[..length] : text)?.Replace('\0', '\uFFFD');
}
