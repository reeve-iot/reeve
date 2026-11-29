using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Common;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Infrastructure.Workloads.Extension;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Abstractions.Update;
using Reeve.Workloads.Domain.DesiredSpec;
using HostDiff = Reeve.Contracts.Workloads.WorkloadUpdateDiffResponse;
using HostWorkloadDiff = Reeve.Contracts.Workloads.WorkloadUpdateWorkloadDiff;
using LibraryDiff = Reeve.Workloads.Abstractions.Contracts.WorkloadUpdateDiffResponse;

namespace Reeve.Infrastructure.Workloads.Update;

public sealed record WorkloadUpdateReview
{
    public required HostDiff Response { get; init; }

    public DeploymentPermitFacts? Facts { get; init; }

    public DeploymentPermitDecision? Permit { get; init; }

    public bool MayApplyUnattended => Permit is { Outcome: DeploymentPermitOutcome.AutoApprove };
}

public interface IWorkloadUpdateReviewService
{
    Task<WorkloadUpdateReview> ReviewAsync(
        Guid pluginInstanceId, string candidateVersion, DeploymentManifest? candidate = null,
        CancellationToken cancellationToken = default);
    Task<WorkloadUpdateReview?> ReviewTypeForInstanceAsync(Guid pluginInstanceId, string candidateVersion,
        DeploymentManifest? candidate = null, CancellationToken cancellationToken = default);
    Task<WorkloadUpdateReview> ReviewTypeAsync(string pluginTypeId, Guid? preferredInstanceId, string candidateVersion,
        DeploymentManifest? candidate = null, CancellationToken cancellationToken = default);
}

public sealed class WorkloadUpdateReviewService(
    IWorkloadUpdateReadService updates,
    IWorkloadRequirementsService requirements,
    IWorkloadInstanceRepository workloadInstances,
    IWorkloadGroupRepository modules,
    IWorkloadGroupManifestSource manifests,
    IWorkloadOrchestratorSettingsService settings,
    IWorkloadProviderRegistry providers,
    IDeploymentPermitContributor contributor,
    Reeve.Infrastructure.Persistence.ReeveDbContext db,
    ILogger<WorkloadUpdateReviewService> logger) : IWorkloadUpdateReviewService
{
    private const string CandidateUnreadable =
        "The update diff could not be computed. The candidate release could not be resolved — the update is blocked until it can be previewed.";

    public async Task<WorkloadUpdateReview?> ReviewTypeForInstanceAsync(Guid pluginInstanceId, string candidateVersion,
        DeploymentManifest? candidate = null, CancellationToken cancellationToken = default)
    {
        var instance = await db.PluginInstances.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == pluginInstanceId, cancellationToken).ConfigureAwait(false);
        return instance is null
            ? null
            : await ReviewTypeAsync(instance.PluginTypeId, pluginInstanceId, candidateVersion, candidate, cancellationToken)
                .ConfigureAwait(false);
    }

    public async Task<WorkloadUpdateReview> ReviewAsync(
        Guid pluginInstanceId, string candidateVersion, DeploymentManifest? candidate = null,
        CancellationToken cancellationToken = default)
    {
        var facts = await updates.GetDiffPreviewAsync(pluginInstanceId, candidateVersion, cancellationToken)
            .ConfigureAwait(false);
        if (!facts.Ok)
        {
            return Blocked(facts.Error ?? CandidateUnreadable, pluginInstanceId, candidateVersion);
        }

        try
        {
            var rows = await workloadInstances.ListByPluginInstanceAsync(pluginInstanceId, cancellationToken)
                .ConfigureAwait(false);
            var moduleId = rows.Select(row => row.GroupId).FirstOrDefault();
            candidate ??= moduleId is null ? null : await ReadCandidateAsync(moduleId, candidateVersion, cancellationToken)
                .ConfigureAwait(false);
            if (candidate is null)
            {
                return Blocked(CandidateUnreadable, pluginInstanceId, candidateVersion);
            }

            var read = await requirements.ForUpdateAsync(pluginInstanceId, candidateVersion, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (read is not { Status: WorkloadRequirementsStatus.Found, Read: { } requirementsRead })
            {
                return Blocked(read.Message ?? CandidateUnreadable, pluginInstanceId, candidateVersion);
            }

            var permitFacts = DeploymentPermitFacts.FromPreview(facts, candidate);
            var permit = contributor.EvaluateWith(permitFacts, candidate);
            var privileges = await AddedPrivilegesAsync(candidate, requirementsRead, rows, cancellationToken)
                .ConfigureAwait(false);

            return new WorkloadUpdateReview
            {
                Response = Project(facts, candidate, permit, privileges),
                Facts = permitFacts,
                Permit = permit,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Update review for instance {InstanceId} → {Version} could not be built; returning a blocked result.",
                pluginInstanceId, LogValue.Safe(candidateVersion));
            return Blocked(CandidateUnreadable, pluginInstanceId, candidateVersion);
        }
    }

    public async Task<WorkloadUpdateReview> ReviewTypeAsync(string pluginTypeId, Guid? preferredInstanceId,
        string candidateVersion, DeploymentManifest? candidate = null, CancellationToken cancellationToken = default)
    {
        var key = pluginTypeId.Trim().ToLowerInvariant();
        var allInstances = await db.PluginInstances.AsNoTracking()
            .Where(i => i.PluginTypeId.Trim().ToLower() == key && i.DeletingSinceUtc == null)
            .OrderBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).Select(i => i.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return await ReviewMembersAsync(allInstances, preferredInstanceId, candidateVersion, candidate, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task<WorkloadUpdateReview> ReviewMembersAsync(IReadOnlyList<Guid> orderedInstanceIds,
        Guid? preferredInstanceId, string candidateVersion, DeploymentManifest? candidate, CancellationToken cancellationToken)
    {
        var members = new List<Guid>();
        foreach (var id in orderedInstanceIds)
            if ((await workloadInstances.ListByPluginInstanceAsync(id, cancellationToken).ConfigureAwait(false)).Count > 0)
                members.Add(id);
        if (members.Count == 0 && orderedInstanceIds.Count > 0)
            members.Add(preferredInstanceId is { } p && orderedInstanceIds.Contains(p) ? p : orderedInstanceIds[0]);
        var reviews = new List<(Guid InstanceId, WorkloadUpdateReview Review)>();
        foreach (var id in members)
            reviews.Add((id, await ReviewAsync(id, candidateVersion, candidate, cancellationToken).ConfigureAwait(false)));
        return MergeInstanceReviews(reviews, preferredInstanceId);
    }

    internal static WorkloadUpdateReview MergeInstanceReviews(
        IReadOnlyList<(Guid InstanceId, WorkloadUpdateReview Review)> reviews, Guid? preferredInstanceId)
    {
        if (reviews.Count == 0)
            return new WorkloadUpdateReview { Response = HostDiff.Blocked("No workload instance is available to review.") };

        var preferred = reviews.FirstOrDefault(r => r.InstanceId == preferredInstanceId);
        if (preferred.Review is null) preferred = reviews[0];
        var preferredReview = preferred.Review;
        var firstBlocked = reviews.FirstOrDefault(r => !r.Review.Response.Ok);
        var reasons = reviews.SelectMany(r => r.Review.Permit?.ParkReasons ?? [])
            .GroupBy(r => r.Kind).Select(g => new DeploymentParkReason
            {
                Kind = g.Key, Detail = g.First().Detail,
                Fields = g.SelectMany(r => r.Fields).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            }).OrderBy(r => r.Kind).ToArray();
        var permit = reviews.Any(r => r.Review.Permit?.Outcome == DeploymentPermitOutcome.Park)
            ? new DeploymentPermitDecision { Outcome = DeploymentPermitOutcome.Park, ParkReasons = reasons,
                InformationalNotes = reviews.SelectMany(r => r.Review.Permit?.InformationalNotes ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() }
            : reviews.Any(r => !r.Review.Response.Ok || r.Review.Permit is null) ? null : preferredReview.Permit;
        var instanceRows = reviews.Select(r => new Reeve.Contracts.Workloads.WorkloadUpdateInstanceReview
        {
            ModuleInstanceId = r.InstanceId, Ok = r.Review.Response.Ok, Error = r.Review.Response.Error,
            RequiresApprove = r.Review.Response.RequiresApprove, Workloads = r.Review.Response.Workloads,
        }).ToArray();
        var response = firstBlocked.Review is not null
            ? firstBlocked.Review.Response with { ModuleInstanceId = preferred.InstanceId, Instances = instanceRows }
            : preferredReview.Response with
        {
            ModuleInstanceId = preferred.InstanceId,
            AnySecurityEscalation = reviews.Any(r => r.Review.Response.AnySecurityEscalation),
            AnyProtocolFloorRaised = reviews.Any(r => r.Review.Response.AnyProtocolFloorRaised),
            AnyProtocolUnparseable = reviews.Any(r => r.Review.Response.AnyProtocolUnparseable),
            AnyApiSchemaChanged = reviews.Any(r => r.Review.Response.AnyApiSchemaChanged),
            AnyApiSchemaUnparseable = reviews.Any(r => r.Review.Response.AnyApiSchemaUnparseable),
            AnyNewRequiredParameters = reviews.Any(r => r.Review.Response.AnyNewRequiredParameters),
            AnyAddedWorkloadRequiresApproval = reviews.Any(r => r.Review.Response.AnyAddedWorkloadRequiresApproval),
            RequiresApprove = reviews.Any(r => r.Review.Response.RequiresApprove),
            InformationalNotes = reviews.SelectMany(r => r.Review.Response.InformationalNotes).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            AddedWorkloadIds = reviews.SelectMany(r => r.Review.Response.AddedWorkloadIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            RemovedWorkloadIds = reviews.SelectMany(r => r.Review.Response.RemovedWorkloadIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            Instances = instanceRows,
        };
        return new WorkloadUpdateReview { Response = response, Permit = permit, Facts = preferredReview.Facts };
    }

    internal static HostDiff Project(
        LibraryDiff facts,
        DeploymentManifest candidate,
        DeploymentPermitDecision permit,
        IReadOnlyDictionary<string, IReadOnlyList<Reeve.Contracts.Workloads.ConsentPrivilegeItem>> privileges)
    {
        var workloadAxes = facts.Workloads
            .Select(w => ReeveWorkloadAxes.Compute(w.IsAdded, w.FromExtensions, w.ToExtensions, w.PreviousUnreadable))
            .ToList();
        var workloads = facts.Workloads.Select((w, index) =>
        {
            var coded = privileges.TryGetValue(w.WorkloadId, out var items) ? items : [];
            var reeve = workloadAxes[index];
            return new HostWorkloadDiff
            {
                WorkloadId = w.WorkloadId,
                IsAdded = w.IsAdded,
                FromDigest = w.FromDigest,
                ToDigest = w.ToDigest,
                DigestChanged = w.DigestChanged,
                SecurityChange = w.SecurityChange,
                Escalations = w.IsAdded ? ConsentPrivilegeCatalog.DangerLabels(coded) : w.Escalations,
                Narrowings = w.Narrowings,
                InformationalChanges = w.InformationalChanges,
                AddedPrivileges = coded,
                FromProtocolVersion = reeve.FromProtocolVersion,
                ToProtocolVersion = reeve.ToProtocolVersion,
                ProtocolFloorRaised = reeve.ProtocolFloorRaised,
                ProtocolUnparseable = reeve.ProtocolUnparseable,
                FromApiSchema = reeve.FromApiSchema,
                ToApiSchema = reeve.ToApiSchema,
                ApiSchemaChanged = reeve.ApiSchemaChanged,
                ApiSchemaUnparseable = reeve.ApiSchemaUnparseable,
                NewRequiredParameters = w.NewRequiredParameters,
                AddedWorkloadRequiresApproval = w.IsAdded
                    && DeploymentPermitEvaluator.AddedWorkloadRequiresApproval(candidate, w.WorkloadId),
                FromResources = w.FromResources,
                ToResources = w.ToResources,
                ResourcesChanged = w.ResourcesChanged,
                OperatorResourceOverrides = w.OperatorResourceOverrides,
            };
        }).ToList();

        var anyAddedRequiresApproval = workloads.Any(w => w.AddedWorkloadRequiresApproval);
        var axes = ReeveUpdateAxesRollup.Of(workloadAxes);

        return new HostDiff
        {
            Ok = true,
            ModuleInstanceId = facts.GroupInstanceId,
            FromVersion = facts.FromVersion,
            ToVersion = facts.ToVersion,
            Workloads = workloads,
            AddedWorkloadIds = facts.AddedWorkloadIds,
            RemovedWorkloadIds = facts.RemovedWorkloadIds,
            AnySecurityEscalation = facts.AnySecurityEscalation,
            AnyProtocolFloorRaised = axes.AnyProtocolFloorRaised,
            AnyProtocolUnparseable = axes.AnyProtocolUnparseable,
            AnyApiSchemaChanged = axes.AnyApiSchemaChanged,
            AnyApiSchemaUnparseable = axes.AnyApiSchemaUnparseable,
            AnyNewRequiredParameters = facts.AnyNewRequiredParameters,
            AnyAddedWorkloadRequiresApproval = anyAddedRequiresApproval,
            RequiresApprove = axes.RequiresApprove(facts.AnySecurityEscalation, anyAddedRequiresApproval),
            InformationalNotes = permit.InformationalNotes,
        };
    }

    private static WorkloadUpdateReview Blocked(string error, Guid pluginInstanceId, string candidateVersion) => new()
    {
        Response = HostDiff.Blocked(error, pluginInstanceId, candidateVersion),
    };

    private async Task<DeploymentManifest?> ReadCandidateAsync(
        string moduleId, string candidateVersion, CancellationToken cancellationToken)
    {
        var module = await modules.GetAsync(moduleId, cancellationToken).ConfigureAwait(false);
        return module is null
            ? null
            : (await manifests.GetAtVersionAsync(module.SourceKey, moduleId, candidateVersion, cancellationToken)
                .ConfigureAwait(false)).Manifest;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<Reeve.Contracts.Workloads.ConsentPrivilegeItem>>> AddedPrivilegesAsync(
        DeploymentManifest candidate,
        WorkloadRequirementsRead read,
        IReadOnlyList<Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance> rows,
        CancellationToken cancellationToken)
    {
        var effective = (await settings.GetAsync(cancellationToken).ConfigureAwait(false)).EffectiveProvider;
        var bound = WorkloadBoundProvider.Of(rows) ?? effective;
        var rowByWorkload = rows.ToDictionary(row => row.WorkloadId, StringComparer.Ordinal);
        var result = new Dictionary<string, IReadOnlyList<Reeve.Contracts.Workloads.ConsentPrivilegeItem>>(StringComparer.Ordinal);

        foreach (var workload in candidate.Workloads)
        {
            if (!read.After.TryGetValue(workload.Id, out var required))
            {
                continue;
            }

            var stored = rowByWorkload.TryGetValue(workload.Id, out var row)
                ? row.GetResolvedParameters()
                : new Dictionary<string, string?>(StringComparer.Ordinal);
            var provider = providers.Describe(row?.Provider ?? bound);
            IReadOnlyDictionary<string, string?> resolved;
            try
            {
                resolved = WorkloadParameterResolver.Resolve(workload, stored, provider);
            }
            catch (WorkloadParameterResolutionException)
            {
                resolved = stored;
            }

            result[workload.Id] = ConsentPrivilegeCatalog.Project(required, resolved);
        }

        return result;
    }
}
