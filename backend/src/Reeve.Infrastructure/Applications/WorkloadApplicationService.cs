using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Workloads;
using Reeve.Contracts.Applications;
using Reeve.Domain.Applications;
using Reeve.Domain.Permissions;
using Reeve.Domain.Workloads;
using Reeve.EntityFrameworkCore.AdvisoryLocks;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Preview;
using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain.DesiredSpec;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;

namespace Reeve.Infrastructure.Applications;

public sealed class ApplicationNotFoundException(string message) : Exception(message);

public sealed class ApplicationRefusedException(string code, string message) : Exception(message)
{
    public const string RequirementsChanged = "requirements_changed";

    public const string Invalid = "invalid";

    public const string Held = "held";

    public const string Busy = "busy";

    public string Code { get; } = code;
}

public interface IWorkloadApplicationService
{
    IReadOnlyList<ApplicationTypeDto> ListTypes();

    Task<IReadOnlyList<ApplicationDto>> ListAsync(CancellationToken cancellationToken);

    Task<ApplicationDto> GetAsync(Guid id, CancellationToken cancellationToken);

    Task<ApplicationPreviewResponse> PreviewAsync(
        string typeId, ApplicationPreviewRequest request, CancellationToken cancellationToken);

    Task<ApplicationDto> DeployAsync(
        Guid actorUserId, string typeId, ApplicationDeployRequest request, CancellationToken cancellationToken);

    Task<ApplicationDto> SetEnabledAsync(Guid actorUserId, Guid id, bool enabled, CancellationToken cancellationToken);

    Task RemoveAsync(Guid actorUserId, Guid id, bool purgeData, CancellationToken cancellationToken);
}

public sealed partial class WorkloadApplicationService(
    ReeveDbContext db,
    IApplicationTypeCatalog catalog,
    IWorkloadInstallPreviewService preview,
    IWorkloadRequirementsService requirements,
    IWorkloadLifecycleService lifecycle,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadGroupRepository groups,
    IWorkloadProviderSwitchGate switchGate,
    IWorkloadOrchestratorSettingsService orchestratorSettings,
    IWorkloadProviderRegistry providers,
    IAttachmentPinBuilder attachmentPins,
    IApplicationConsentEnforcer enforcer,
    IClusterMutexProvider mutexes,
    IAuthorizationService authorization,
    IDeploymentCapabilities capabilities,
    IAuditWriter auditWriter,
    ISystemClock clock,
    ILogger<WorkloadApplicationService> logger) : IWorkloadApplicationService
{
    private static readonly IReadOnlyDictionary<string, string?> NoValues =
        new Dictionary<string, string?>(StringComparer.Ordinal);

    public IReadOnlyList<ApplicationTypeDto> ListTypes()
        => [.. catalog.Types.Select(type => new ApplicationTypeDto
        {
            TypeId = type.TypeId,
            DisplayName = type.DisplayName,
            Version = type.Version,
            Singleton = type.Singleton,
            DeploymentJson = type.DeploymentJson,
        })];

    public async Task<IReadOnlyList<ApplicationDto>> ListAsync(CancellationToken cancellationToken)
    {
        var applications = await db.WorkloadApplications.AsNoTracking()
            .OrderBy(application => application.CreatedAtUtc).ThenBy(application => application.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var typeIds = applications.Select(application => application.TypeId).Distinct(StringComparer.Ordinal).ToList();
        var versions = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var typeId in typeIds)
        {
            versions[typeId] = (await groups.GetAsync(typeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        }

        var releases = await db.WorkloadApplicationReleases.AsNoTracking()
            .Where(release => typeIds.Contains(release.TypeId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<ApplicationDto>(applications.Count);
        foreach (var application in applications)
        {
            var version = versions[application.TypeId];
            var release = releases.FirstOrDefault(candidate =>
                candidate.TypeId == application.TypeId && candidate.Version == version);
            result.Add(await ToDtoAsync(application, version, release?.DeploymentJson, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    public async Task<ApplicationDto> GetAsync(Guid id, CancellationToken cancellationToken)
        => await ToDtoAsync(await FindAsync(id, tracked: false, cancellationToken).ConfigureAwait(false), cancellationToken)
            .ConfigureAwait(false);

    public async Task<ApplicationPreviewResponse> PreviewAsync(
        string typeId, ApplicationPreviewRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var type = RequireType(typeId);
        var parameters = request.Parameters ?? NoValues;
        if (NotOfferedWorkloadSurface.RefusalFor(parameters) is { } notOffered)
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, notOffered);
        }

        var provider = request.Provider
            ?? (await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        var consent = await preview.GetDeploymentConsentPreviewAsync(
                type.Deployment, type.TypeId, type.Version, parameters, provider, cancellationToken)
            .ConfigureAwait(false);
        if (!consent.Ok)
        {
            return new ApplicationPreviewResponse { Consent = consent };
        }

        var read = await ReadInstallAsync(type, parameters, cancellationToken).ConfigureAwait(false);
        return new ApplicationPreviewResponse
        {
            Consent = consent,
            RequirementsFingerprint = read.Fingerprint,
            RequiresPrivilegedInstall = read.After.Values.Any(PrivilegedWideningJudge.Widens),
        };
    }

    public async Task<ApplicationDto> DeployAsync(
        Guid actorUserId, string typeId, ApplicationDeployRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await authorization.EnsurePermissionAsync(actorUserId, PermissionCodes.WorkloadsApprove, cancellationToken)
            .ConfigureAwait(false);
        var type = RequireType(typeId);
        await using var admission = type.Singleton
            ? await AdmitSingletonAsync(type, cancellationToken).ConfigureAwait(false)
            : null;
        await RefuseASecondSingletonAsync(type, cancellationToken).ConfigureAwait(false);
        await RefuseWhileARemovedSingletonIsTornDownAsync(type, cancellationToken).ConfigureAwait(false);

        if (await switchGate.ReadAsync(cancellationToken).ConfigureAwait(false) is { } pending)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Held,
                $"A switch to the workload provider '{pending.DeclaredTarget}' is pending; deploy the application after it.");
        }

        var parameters = request.Parameters ?? NoValues;
        if (NotOfferedWorkloadSurface.RefusalFor(parameters) is { } notOffered)
        {
            throw new ApplicationRefusedException(ApplicationRefusedException.Invalid, notOffered);
        }

        var read = await ReadInstallAsync(type, parameters, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.RequirementsFingerprint, read.Fingerprint, StringComparison.Ordinal))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.RequirementsChanged,
                "What the application requires changed since it was reviewed. Review it again.");
        }

        if (read.After.Values.Any(PrivilegedWideningJudge.Widens))
        {
            capabilities.Ensure(CapabilitySwitches.PrivilegedInstall, CapabilityCaller.Actor, "Deploying a privileged application is refused.");
        }

        var settings = await orchestratorSettings.GetAsync(cancellationToken).ConfigureAwait(false);
        var profile = WorkloadDeploymentConsent.DeriveConsentedDeploymentProfile(
            type.Deployment, parameters, providers.Describe(settings.EffectiveProvider));
        var uncovered = WorkloadConsentEnforcer.Uncovered(read.After, profile);
        if (uncovered.Count > 0)
        {
            throw new InvalidOperationException(
                $"The consent derived for application type '{type.TypeId}' does not cover what it requires: {string.Join("; ", uncovered)}.");
        }

        var id = Guid.NewGuid();
        var application = new WorkloadApplication(
            id,
            type.TypeId,
            string.IsNullOrWhiteSpace(request.DisplayName) ? type.DisplayName : request.DisplayName,
            profile,
            actorUserId,
            clock.UtcNow);
        await RecordReleaseAsync(type, cancellationToken).ConfigureAwait(false);

        var pins = await attachmentPins.PinsAsync(
                WorkloadConsentEnforcer.ConsentedOperatorNetworkNames(read.After, profile), cancellationToken)
            .ConfigureAwait(false);
        var materialized = await lifecycle.MaterializeAsync(
            new WorkloadGroupInstall
            {
                GroupInstanceId = id,
                GroupId = type.TypeId,
                SourceKey = ApplicationManifestSource.SourceKey,
                Version = type.Version,
                Parameters = parameters,
                AttachmentPins = pins,
                RequirementsFingerprint = read.Fingerprint,
                SuppressReconcileNudge = true,
            },
            cancellationToken).ConfigureAwait(false);
        if (materialized.Outcome != WorkloadMaterializeOutcome.Materialized)
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                materialized.Message ?? $"The application could not be deployed ({materialized.Outcome}).");
        }

        await StoreParametersAsync(type, id, parameters, cancellationToken).ConfigureAwait(false);
        await RecordOwnerAsync(type, application, cancellationToken).ConfigureAwait(false);
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "application.deployed", "WorkloadApplication", id, new
            {
                application.TypeId,
                type.Version,
                requirementsFingerprint = read.Fingerprint,
            }),
            cancellationToken).ConfigureAwait(false);
        LogDeployed(logger, id, type.TypeId, type.Version);
        return await ToDtoAsync(application, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ApplicationDto> SetEnabledAsync(
        Guid actorUserId, Guid id, bool enabled, CancellationToken cancellationToken)
    {
        var application = await FindAsync(id, tracked: true, cancellationToken).ConfigureAwait(false);
        if (application.IsEnabled != enabled)
        {
            application.SetEnabled(enabled, clock.UtcNow);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await auditWriter.WriteAsync(
                new AuditEntry(actorUserId, enabled ? "application.started" : "application.stopped", "WorkloadApplication", id, new
                {
                    application.TypeId,
                }),
                cancellationToken).ConfigureAwait(false);
        }

        await enforcer.EnforceAsync(application, cancellationToken).ConfigureAwait(false);
        return await ToDtoAsync(application, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(Guid actorUserId, Guid id, bool purgeData, CancellationToken cancellationToken)
    {
        var application = await FindAsync(id, tracked: true, cancellationToken).ConfigureAwait(false);
        var retention = purgeData ? WorkloadRetention.PurgeAll : WorkloadRetention.RetainAll;
        await lifecycle.BeginUninstallAsync(id, retention, cancellationToken).ConfigureAwait(false);
        var rows = await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false);
        if (rows.Any(row => row.State != WorkloadInstanceState.Terminating || row.Retention != retention))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                "Not every workload of the application was marked for teardown with the data choice asked for, so it was not removed. Remove it again.");
        }

        db.WorkloadApplications.Remove(application);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await auditWriter.WriteAsync(
            new AuditEntry(actorUserId, "application.removed", "WorkloadApplication", id, new
            {
                application.TypeId,
                purgeData,
            }),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordOwnerAsync(ApplicationType type, WorkloadApplication application, CancellationToken cancellationToken)
    {
        await using var write = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (type.Singleton)
        {
            await db.Database.AdvisoryXactLockAsync(
                    AdvisoryLockKey.FromHashedText($"application-owner:{type.TypeId}"), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            await RefuseASecondSingletonAsync(type, cancellationToken).ConfigureAwait(false);
        }

        db.WorkloadApplications.Add(application);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await write.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task RefuseASecondSingletonAsync(ApplicationType type, CancellationToken cancellationToken)
    {
        if (type.Singleton
            && await db.WorkloadApplications.AnyAsync(application => application.TypeId == type.TypeId, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                $"An installation runs one '{type.DisplayName}' application, and it is deployed already. Change or remove the deployed one.");
        }
    }

    private async Task RefuseWhileARemovedSingletonIsTornDownAsync(ApplicationType type, CancellationToken cancellationToken)
    {
        if (!type.Singleton)
        {
            return;
        }

        var terminating = await workloadInstances.ListByStateAsync(WorkloadInstanceState.Terminating, cancellationToken)
            .ConfigureAwait(false);
        if (terminating.Any(row => string.Equals(row.GroupId, type.TypeId, StringComparison.Ordinal)))
        {
            throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"The workloads of a removed '{type.DisplayName}' application are still being torn down. Deploy it again once they are gone.");
        }
    }

    private async Task<IClusterMutex> AdmitSingletonAsync(ApplicationType type, CancellationToken cancellationToken)
        => await mutexes.TryAcquireAsync($"application-deploy:{type.TypeId}", cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationRefusedException(
                ApplicationRefusedException.Busy,
                $"Another deployment of '{type.DisplayName}' is in progress. Try again once it finishes.");

    private async Task StoreParametersAsync(
        ApplicationType type, Guid id, IReadOnlyDictionary<string, string?> parameters, CancellationToken cancellationToken)
    {
        var rows = await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var workload = type.Deployment.Workloads
                .FirstOrDefault(candidate => string.Equals(candidate.Id, row.WorkloadId, StringComparison.Ordinal));
            if (workload is not null)
            {
                await lifecycle.SetParametersAsync(
                        row.Id, WorkloadDeploymentParameterScope.ForWorkload(workload, parameters), cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private ApplicationType RequireType(string typeId)
        => catalog.Find(typeId) ?? throw new ApplicationNotFoundException($"This build of Reeve has no application type '{typeId}'.");

    private async Task<WorkloadApplication> FindAsync(Guid id, bool tracked, CancellationToken cancellationToken)
    {
        var query = tracked ? db.WorkloadApplications : db.WorkloadApplications.AsNoTracking();
        return await query.FirstOrDefaultAsync(application => application.Id == id, cancellationToken).ConfigureAwait(false)
            ?? throw new ApplicationNotFoundException($"No application '{id}' is deployed.");
    }

    private async Task<WorkloadRequirementsRead> ReadInstallAsync(
        ApplicationType type, IReadOnlyDictionary<string, string?> parameters, CancellationToken cancellationToken)
    {
        var result = await requirements.ForInstallAsync(
            new WorkloadInstallRequirementsQuery
            {
                GroupId = type.TypeId,
                SourceKey = ApplicationManifestSource.SourceKey,
                Version = type.Version,
                Parameters = parameters,
            },
            cancellationToken).ConfigureAwait(false);
        return result is { Status: WorkloadRequirementsStatus.Found, Read: { } read }
            ? read
            : throw new ApplicationRefusedException(
                ApplicationRefusedException.Invalid,
                result.Message ?? $"The requirements of application type '{type.TypeId}' could not be read ({result.Status}).");
    }

    private async Task RecordReleaseAsync(ApplicationType type, CancellationToken cancellationToken)
        => await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO core.workload_application_releases (type_id, version, deployment_json, recorded_at_utc)
                 VALUES ({type.TypeId}, {type.Version}, {type.DeploymentJson}, {clock.UtcNow})
                 ON CONFLICT (type_id, version) DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<ApplicationDto> ToDtoAsync(WorkloadApplication application, CancellationToken cancellationToken)
    {
        var version = (await groups.GetAsync(application.TypeId, cancellationToken).ConfigureAwait(false))?.InstalledVersion;
        var release = version is null
            ? null
            : await db.WorkloadApplicationReleases.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.TypeId == application.TypeId && candidate.Version == version, cancellationToken)
                .ConfigureAwait(false);
        return await ToDtoAsync(application, version, release?.DeploymentJson, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ApplicationDto> ToDtoAsync(
        WorkloadApplication application, string? version, string? deploymentJson, CancellationToken cancellationToken)
    {
        var rows = await workloadInstances.ListByPluginInstanceAsync(application.Id, cancellationToken).ConfigureAwait(false);
        return new ApplicationDto
        {
            Id = application.Id,
            TypeId = application.TypeId,
            DisplayName = application.DisplayName,
            Enabled = application.IsEnabled,
            CreatedAtUtc = application.CreatedAtUtc,
            Version = version,
            DeploymentJson = deploymentJson,
            Workloads = [.. rows
                .OrderBy(row => row.WorkloadId, StringComparer.Ordinal)
                .Select(row => new ApplicationWorkloadDto
                {
                    WorkloadInstanceId = row.Id,
                    WorkloadId = row.WorkloadId,
                    State = row.State.ToString(),
                })],
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deployed application {ApplicationId} of type '{TypeId}' at version {Version}.")]
    private static partial void LogDeployed(ILogger logger, Guid applicationId, string typeId, string version);
}
