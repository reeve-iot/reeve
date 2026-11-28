using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Domain;

namespace Reeve.Infrastructure.Tests.Workloads;

public sealed class RecordingDeploymentConsentStore : IDeploymentConsentStore
{
    private readonly Dictionary<(Guid, string), ConsentedDeploymentProfile?> profiles = new();

    public List<(Guid SourceId, string ModuleId, ConsentedDeploymentProfile? Profile)> ProfileWrites { get; } = [];

    public void Seed(Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile)
        => profiles[Key(sourceId, moduleId)] = profile;

    public ConsentedDeploymentProfile? Profile(Guid sourceId, string moduleId)
        => profiles.GetValueOrDefault(Key(sourceId, moduleId));

    public Task<ConsentedDeploymentProfile?> GetProfileAsync(
        Guid sourceId, string moduleId, CancellationToken cancellationToken)
        => Task.FromResult(profiles.GetValueOrDefault(Key(sourceId, moduleId)));

    public Task<bool> SetProfileAsync(
        Guid sourceId, string moduleId, ConsentedDeploymentProfile? profile,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        if (sourceId == Guid.Empty || string.IsNullOrWhiteSpace(moduleId))
        {
            return Task.FromResult(false);
        }

        ProfileWrites.Add((sourceId, moduleId, profile));
        Events.Add("setProfile");
        profiles[Key(sourceId, moduleId)] = profile;
        return Task.FromResult(true);
    }

    public Task RemoveAsync(string moduleId, CancellationToken cancellationToken)
    {
        Events.Add("remove");
        foreach (var key in profiles.Keys.ToList())
        {
            if (string.Equals(key.Item2, moduleId.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                profiles.Remove(key);
            }
        }

        return Task.CompletedTask;
    }

    public List<string> Events { get; } = [];

    public void Note(string what) => Events.Add(what);

    public PluginGrant? EffectiveGrant { get; set; }

    public void SeedEffectiveGrant(string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> workloads)
    {
        var grant = new PluginGrant(
            Guid.NewGuid(), moduleId, grantedCodes: [], grantedDeviceTypes: [], grantedHosts: [],
            DateTimeOffset.UnixEpoch, installedVersion: "1.0.0");
        grant.SetConsentedProfile(new ConsentedDeploymentProfile(workloads), DateTimeOffset.UnixEpoch);
        EffectiveGrant = grant;
    }

    public Task<PluginGrant?> GetEffectiveGrantAsync(string moduleId, CancellationToken cancellationToken)
        => Task.FromResult(EffectiveGrant);

    public Task<bool> WidenProfileAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, WorkloadPrivilegeRequirements> required,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        if (sourceId == Guid.Empty || string.IsNullOrWhiteSpace(moduleId))
        {
            return Task.FromResult(false);
        }

        var recorded = profiles.GetValueOrDefault(Key(sourceId, moduleId))?.Workloads;
        var merged = new Dictionary<string, WorkloadPrivilegeRequirements>(
            recorded ?? new Dictionary<string, WorkloadPrivilegeRequirements>(), StringComparer.Ordinal);
        foreach (var (workloadId, requirements) in required)
        {
            if (recorded?.TryGetValue(workloadId, out var consented) != true || !consented!.Covers(requirements, out _))
            {
                merged[workloadId] = requirements;
            }
        }

        Events.Add("widenProfile");
        var profile = profiles.GetValueOrDefault(Key(sourceId, moduleId)) is { } prior
            ? prior with { Workloads = merged }
            : new ConsentedDeploymentProfile(merged);
        ProfileWrites.Add((sourceId, moduleId, profile));
        profiles[Key(sourceId, moduleId)] = profile;
        return Task.FromResult(true);
    }

    public Task<bool> RecordAttachmentNamesAsync(
        Guid sourceId, string moduleId, IReadOnlyDictionary<string, IReadOnlyList<string>> attachmentNames,
        DateTimeOffset updatedAtUtc, CancellationToken cancellationToken)
    {
        if (profiles.GetValueOrDefault(Key(sourceId, moduleId)) is not { } recorded)
        {
            return Task.FromResult(false);
        }

        var merged = new Dictionary<string, IReadOnlyList<string>>(recorded.AttachmentNames, StringComparer.Ordinal);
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

        Events.Add("recordAttachmentNames");
        var profile = recorded with { AttachmentNames = merged };
        ProfileWrites.Add((sourceId, moduleId, profile));
        profiles[Key(sourceId, moduleId)] = profile;
        return Task.FromResult(true);
    }

    private static (Guid, string) Key(Guid sourceId, string moduleId)
        => (sourceId, moduleId.Trim().ToLowerInvariant());
}
