using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Update;

namespace Reeve.Infrastructure.Workloads.ModuleSwap;

public sealed class ModuleSwapCoordinator : IModuleSwapCoordinator, IDisposable
{
    private readonly IClusterBus _bus;
    private readonly IReplicaIdentity _replicaIdentity;
    private readonly IModuleSwapReporter _reporter;
    private readonly IWorkloadUpdateWalkTrigger _walkTrigger;
    private readonly IWorkloadClock _clock;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ModuleSwapCoordinator> _logger;
    private readonly ReplicaReportStore _reports;
    private readonly IPluginRollCensus _census;
    private readonly CancellationTokenSource _stopping = new();
    private readonly TimeProvider _time;
    private PeriodicTimer? _pruneTimer;
    private int _consecutiveCensusFaults;

    private IDisposable? _subscription;

    public ModuleSwapCoordinator(
        IClusterBus bus,
        IReplicaIdentity replicaIdentity,
        IModuleSwapReporter reporter,
        IWorkloadUpdateWalkTrigger walkTrigger,
        IWorkloadClock clock,
        IServiceScopeFactory scopes,
        ILogger<ModuleSwapCoordinator> logger,
        IPluginRollCensus census,
        IOwnershipCoordinationMode coordinationMode,
        IOptions<PluginRollOptions>? rollOptions = null,
        TimeProvider? timeProvider = null)
    {
        _bus = bus;
        _replicaIdentity = replicaIdentity;
        _reporter = reporter;
        _walkTrigger = walkTrigger;
        _clock = clock;
        _scopes = scopes;
        _logger = logger;
        _census = census;
        _time = timeProvider ?? TimeProvider.System;
        _reports = new ReplicaReportStore(_time);

        _subscription = _bus.Subscribe<ModuleSwapAck>(
            ClusterChannels.ModuleSwapAck,
            (ack, ct) => OnAckAsync(ack, ct),
            onReconcile: ct => ReconnectAsync(ct));

        _reporter.FoldPublishesInto(OnAckAsync);

        if (coordinationMode.IsClustered && rollOptions is not null)
        {
            var liveness = rollOptions.Value.ReplicaLiveness;
            _pruneTimer = new PeriodicTimer(liveness, _time);
            _ = PruneReportsAsync(_pruneTimer, liveness, _stopping.Token);
        }
    }

    private async Task PruneReportsAsync(PeriodicTimer timer, TimeSpan liveness, CancellationToken cancellationToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    var members = await _census.ReadAsync(cancellationToken).ConfigureAwait(false);
                    RetainReports([.. members.Select(m => m.ReplicaId)], liveness);
                    _consecutiveCensusFaults = 0;
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    if (++_consecutiveCensusFaults == 3)
                    {
                        _logger.LogWarning(ex, "Module-swap coordinator: the census has failed for several consecutive prune ticks; pruning is paused.");
                    }
                    else
                    {
                        _logger.LogDebug(ex, "Module-swap coordinator: the census could not be read; this prune tick is skipped.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ReconnectAsync(CancellationToken cancellationToken)
    {
        await RequestFleetReAnnounceAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _reporter.AnnounceAllLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Module-swap coordinator: this replica's re-announce after a reconnect failed.");
        }
    }

    internal Task OnAckAsync(ModuleSwapAck ack, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ack.ReplicaId) || string.IsNullOrWhiteSpace(ack.ModuleId)
            || ack.ToReport() is not { } report)
        {
            return Task.CompletedTask;
        }

        if (_reports.Accept(report))
        {
            _walkTrigger.Wake();
        }

        return Task.CompletedTask;
    }

    public ReplicaTypeReport? ReadReport(string replicaId, string pluginTypeId, Guid censusIncarnation)
        => _reports.Read(replicaId, pluginTypeId, censusIncarnation);

    public void RetainReports(IReadOnlyCollection<string> liveReplicaIds, TimeSpan liveness)
        => _reports.Retain([.. liveReplicaIds, _replicaIdentity.ReplicaId], liveness);

    public Task CommitAsync(string sourceKey, string pluginTypeId, string targetVersion, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetVersion);
        if (!Guid.TryParse(sourceKey, out var repositoryId))
        {
            throw new InvalidOperationException(
                $"Module '{pluginTypeId}' is recorded under source key '{sourceKey}', which is not a repository id; nothing was committed.");
        }

        return CommitInstalledVersionAsync(repositoryId, pluginTypeId, targetVersion, cancellationToken);
    }

    private async Task CommitInstalledVersionAsync(
        Guid repositoryId, string moduleId, string targetVersion, CancellationToken cancellationToken)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        var grant = DeploymentGrantPrecedence.ForSource(
            await db.PluginGrants.Where(row => row.RepositoryId == repositoryId).ToListAsync(cancellationToken).ConfigureAwait(false),
            repositoryId, moduleId);
        if (grant is null)
        {
            _logger.LogWarning(
                "Module-swap coordinator: no grant for '{ModuleId}' from repository {RepositoryId}; {TargetVersion} is swapped without recording it on the grant.",
                moduleId, repositoryId, targetVersion);
        }

        var installation = PluginInstallationPrecedence.Pick(
            await db.PluginInstallations.Where(row => row.RepositoryId == repositoryId)
                .ToListAsync(cancellationToken).ConfigureAwait(false),
            moduleId);
        if (string.Equals(installation?.InstalledVersion, targetVersion, StringComparison.Ordinal)
            && (grant is null || string.Equals(grant.InstalledVersion, targetVersion, StringComparison.Ordinal)))
        {
            return;
        }

        if (installation is null
            && grant is null
            && await PluginInstallationWriter.HoldsOtherSourceAsync(db, repositoryId, moduleId, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning(
                "Module-swap coordinator: '{ModuleId}' is installed from another repository now; {TargetVersion} from repository {RepositoryId} is not recorded.",
                moduleId, targetVersion, repositoryId);
            return;
        }

        var release = await db.PluginRepositoryReleases.AsNoTracking()
            .FirstOrDefaultAsync(row => row.RepositoryId == repositoryId && row.Version == targetVersion, cancellationToken)
            .ConfigureAwait(false);
        if (release is null || !PluginArtifactStore.TryNormalizeDigest(release.Sha256, out _))
        {
            throw new InvalidOperationException(
                $"Module '{moduleId}' version {targetVersion} has no release with an artifact digest in repository {repositoryId}; nothing was committed.");
        }

        grant?.SetInstalledVersion(targetVersion, _clock.UtcNow);
        await PluginInstallationWriter.UpsertAsync(
            db, repositoryId, grant?.PluginTypeId ?? moduleId, targetVersion, Guid.Empty, _clock.UtcNow,
            cancellationToken, artifactSha256: release.Sha256, artifactManifestJson: release.ManifestJson,
            audit: scope.ServiceProvider.GetService<Reeve.Application.Auditing.IAuditWriter>())
            .ConfigureAwait(false);
        await PluginInstallationWriter.RetireOtherSourcesAsync(db, repositoryId, grant?.PluginTypeId ?? moduleId, cancellationToken)
            .ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RequestFleetReAnnounceAsync(CancellationToken cancellationToken)
    {
        var nudge = new ModuleSwapAck(
            _replicaIdentity.ReplicaId,
            ModuleSwapAck.AnnounceNudgePluginType,
            LoadedVersion: string.Empty,
            _clock.UtcNow);

        try
        {
            await _bus.PublishAsync(ClusterChannels.ModuleSwapAck, nudge, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Module-swap coordinator: failed to publish the fleet re-announce nudge; will retry on the next reconcile.");
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _pruneTimer?.Dispose();
        _pruneTimer = null;
        _subscription?.Dispose();
        _subscription = null;
    }
}
