using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Cameras.MediaPlane;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Live;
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
    PoolAbsenceRule poolAbsence,
    IPoolClientFaultSource poolClientFaults,
    IMediaPlaneSettings mediaPlane,
    IEnumerable<IConfigSnapshot> configuration,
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
            PluginFaultsKnown: pluginStartup.IsSettled,
            FaultedPlugins: Faults().Select(fault => fault with { Message = Truncate(fault.Message)! }).ToArray(),
            PluginsWaitingForSecret: waiting.Select(wait => wait with { Reason = Truncate(wait.Reason)! }).ToArray(),
            SecretProvidersKnown: providerRegistry.Providers.All(provider => providerHealth.Get(provider.Id) is not null),
            SecretProviders: providerHealth.All()
                .Select(pair => new SecretProviderStatus(pair.Key, pair.Value.Status, Truncate(pair.Value.Reason), pair.Value.CheckedAt))
                .OrderBy(provider => provider.ProviderId, StringComparer.Ordinal).ToArray(),
            UnresolvedSecretReferences: secretDiagnostics.UnresolvedReferenceCount,
            UnresolvedSecretReferencesScannedAtUtc: secretDiagnostics.UnresolvedReferencesAsOf,
            ReportedAtUtc: time.GetUtcNow(),
            ProcessId: process.Local.ProcessId,
            PluginHealth: health.Select(item => item with { Message = Truncate(item.Message) }).ToArray(),
            ManagedConfigurationErrors: Shortened(configurationErrors.Open),
            ManagedConfigurationAwaitingRestart: Shortened(configurationErrors.AwaitingRestart),
            PoolClientFaults: poolClientFaults.Current().Select(fault => fault with { Reason = Truncate(fault.Reason) }).ToArray(),
            MediaPlaneIngestAddress: plane.ServesIngest ? plane.IngestAddress!.AbsoluteUri : null,
            FailingConfigurationGroups: Groups(status => status.IsFailing),
            UndecidedConfigurationGroups: Groups(status => status.IsUndecided));
    }

    private string[] Groups(Func<ConfigSnapshotStatus, bool> matching) =>
        configuration.Where(snapshot => matching(snapshot.Status))
            .Select(snapshot => snapshot.Group.ToString())
            .Order(StringComparer.Ordinal).ToArray();

    private static ManagedConfigurationError[] Shortened(IEnumerable<ManagedConfigurationError> errors) =>
        errors.Select(error => error with { Reason = Truncate(error.Reason, SingleReasonLength)! }).ToArray();

    private List<FaultedPluginStatus> Faults()
    {
        var faults = new List<FaultedPluginStatus>();
        foreach (var fault in plugins.StandingFaults())
        {
            if (!poolAbsence.Carries(fault.PluginTypeId, fault))
                faults.Add(new FaultedPluginStatus(fault.InstanceId, fault.PluginTypeId, fault.Message));
        }

        return faults.OrderBy(fault => fault.InstanceId).ToList();
    }

    internal static string? Truncate(string? text, int length = TextLength) =>
        (text is not null && text.Length > length ? text[..length] : text)?.Replace('\0', '\uFFFD');
}
