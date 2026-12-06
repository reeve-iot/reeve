using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Workloads.Consent;

public interface IDeploymentConsentStore
{
    Task<ConsentedDeploymentProfile?> GetProfileAsync(Guid sourceId, string moduleId, CancellationToken cancellationToken);

    Task<bool> SetProfileAsync(
        Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken);

    Task<bool> WidenProfileAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken);

    Task<bool> RecordAttachmentNamesAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken);

    Task RemoveAsync(string moduleId, CancellationToken cancellationToken);

    Task<PluginGrant?> GetEffectiveGrantAsync(string moduleId, CancellationToken cancellationToken);
}

public sealed class GrantDeploymentConsentStore(ReeveDbContext db) : IDeploymentConsentStore
{
    public async Task<ConsentedDeploymentProfile?> GetProfileAsync(
        Guid sourceId, string moduleId, CancellationToken cancellationToken)
        => (await ForSourceAsync(sourceId, moduleId, tracked: false, cancellationToken).ConfigureAwait(false))?.ConsentedProfile;

    public async Task<bool> SetProfileAsync(
        Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        var grant = await ForSourceAsync(sourceId, moduleId, tracked: true, cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            return false;
        }

        grant.SetConsentedProfile(profile, updatedAtUtc);
        return true;
    }

    public async Task<bool> WidenProfileAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(required);
        var grant = await ForSourceAsync(sourceId, moduleId, tracked: true, cancellationToken).ConfigureAwait(false);
        if (grant is null)
        {
            return false;
        }

        var recorded = grant.ConsentedProfile?.Workloads;
        var merged = new Dictionary<string, WorkloadPrivilegeRequirements>(
            recorded ?? new Dictionary<string, WorkloadPrivilegeRequirements>(), StringComparer.Ordinal);
        var widened = false;
        foreach (var (workloadId, requirements) in required)
        {
            if (recorded is not null
                && recorded.TryGetValue(workloadId, out var consented)
                && consented.Covers(requirements, out _))
            {
                continue;
            }

            merged[workloadId] = requirements;
            widened = true;
        }

        if (widened)
        {
            grant.SetConsentedProfile(
                grant.ConsentedProfile is { } recordedProfile
                    ? recordedProfile with { Workloads = merged }
                    : new ConsentedDeploymentProfile(merged),
                updatedAtUtc);
        }

        return true;
    }

    public async Task<bool> RecordAttachmentNamesAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attachmentNames);
        var grant = await ForSourceAsync(sourceId, moduleId, tracked: true, cancellationToken).ConfigureAwait(false);
        if (grant?.ConsentedProfile is not { } profile)
        {
            return false;
        }

        var merged = new Dictionary<string, IReadOnlyList<string>>(profile.AttachmentNames, StringComparer.Ordinal);
        foreach (var (workloadId, names) in attachmentNames)
        {
            if (names.Count == 0)
            {
                merged.Remove(workloadId);
            }
            else
            {
                merged[workloadId] = names;
            }
        }

        if (!SameAttachmentNames(profile.AttachmentNames, merged))
        {
            grant.SetConsentedProfile(profile with { AttachmentNames = merged }, updatedAtUtc);
        }

        return true;
    }

    private static bool SameAttachmentNames(
        IReadOnlyDictionary<string, IReadOnlyList<string>> left, IReadOnlyDictionary<string, IReadOnlyList<string>> right)
        => left.Count == right.Count
            && left.All(entry => right.TryGetValue(entry.Key, out var names) && names.SequenceEqual(entry.Value, StringComparer.Ordinal));

    public async Task RemoveAsync(string moduleId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            return;
        }

        var stored = await db.PluginGrants.ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var grant in DeploymentGrantPrecedence.Order(stored.Concat(db.PluginGrants.Local).DistinctBy(g => g.Id), moduleId))
        {
            grant.SetConsentedProfile(null, grant.UpdatedAtUtc);
        }
    }

    public async Task<PluginGrant?> GetEffectiveGrantAsync(string moduleId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(moduleId))
        {
            return null;
        }

        var stored = await db.PluginGrants.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var precedence = DeploymentGrantPrecedence.OrderForConsent(stored, moduleId);
        return precedence.Count > 0 ? precedence[0] : null;
    }

    private async Task<PluginGrant?> ForSourceAsync(
        Guid sourceId, string moduleId, bool tracked, CancellationToken cancellationToken)
    {
        if (sourceId == Guid.Empty || string.IsNullOrWhiteSpace(moduleId))
        {
            return null;
        }

        var pending = db.ChangeTracker.Entries<PluginGrant>()
            .Where(entry => DeploymentGrantPrecedence.IsFor(entry.Entity, sourceId, moduleId))
            .ToList();
        if (pending.Exists(entry => entry.State == EntityState.Deleted))
        {
            return null;
        }

        var local = DeploymentGrantPrecedence.ForSourceForConsent(pending.Select(entry => entry.Entity), sourceId, moduleId);
        if (local is not null)
        {
            return local;
        }

        var query = db.PluginGrants.Where(grant => grant.RepositoryId == sourceId);
        var stored = await (tracked ? query : query.AsNoTracking()).ToListAsync(cancellationToken).ConfigureAwait(false);
        return DeploymentGrantPrecedence.ForSourceForConsent(stored, sourceId, moduleId);
    }
}

public static class DeploymentConsentReads
{
    public static async Task<bool> ConsentsToBackendRestAsync(
        this IDeploymentConsentStore store,
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance,
        CancellationToken cancellationToken)
        => await store.ConsentedBackendRestRequirementsAsync(instance, cancellationToken).ConfigureAwait(false) is not null;

    public static async Task<WorkloadPrivilegeRequirements?> ConsentedBackendRestRequirementsAsync(
        this IDeploymentConsentStore store,
        Reeve.Workloads.Abstractions.Domain.Entities.WorkloadInstance instance,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(instance);
        var grant = await store.GetEffectiveGrantAsync(instance.GroupId, cancellationToken).ConfigureAwait(false);
        return grant?.ConsentedProfile?.Workloads.TryGetValue(instance.WorkloadId, out var consented) == true
            && consented.CallsBackendRest
                ? consented
                : null;
    }
}
