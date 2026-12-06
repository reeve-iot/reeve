using Reeve.Application.Secrets;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Secrets;

public static class WorkloadSecretBindingPolicy
{
    public sealed record WorkloadChange(string WorkloadId, SecretReferenceBindingChange Change);
    public sealed record EffectiveParameters(
        IReadOnlyDictionary<string, string?> Prior,
        IReadOnlyDictionary<string, string?> Candidate,
        IReadOnlySet<string> DroppedKeys);

    public static IReadOnlyDictionary<string, EffectiveParameters> BuildCandidates(
        IEnumerable<WorkloadManifest> workloads,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> priorByWorkload,
        IReadOnlyDictionary<string, string?> submitted,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec,
        IReadOnlySet<string>? keysToDrop = null)
        => workloads.ToDictionary(workload => workload.Id, workload => BuildCandidate(
            workload,
            priorByWorkload.GetValueOrDefault(workload.Id)
                ?? new Dictionary<string, string?>(StringComparer.Ordinal),
            submitted, codec, keysToDrop), StringComparer.Ordinal);

    public static bool MatchesStored(
        IReadOnlyDictionary<string, string?> submitted,
        IEnumerable<IReadOnlyDictionary<string, string?>> storedRows,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec)
    {
        var stored = storedRows.ToArray();
        return submitted.All(entry => stored.Any(held =>
            held.TryGetValue(entry.Key, out var current)
            && Reeve.Workloads.Core.WorkloadParameterMaskPolicy.RetainMaskedValues(held, submitted)
                .TryGetValue(entry.Key, out var kept)
            && string.Equals(current, kept, StringComparison.Ordinal)));
    }

    public static EffectiveParameters BuildCandidate(
        WorkloadManifest workload,
        IReadOnlyDictionary<string, string?> stored,
        IReadOnlyDictionary<string, string?> submitted,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec,
        IReadOnlySet<string>? keysToDrop = null)
    {
        var prior = new Dictionary<string, string?>(stored, StringComparer.Ordinal);
        var workloadKeysToDrop = (keysToDrop ?? new HashSet<string>(StringComparer.Ordinal))
            .Where(key => workload.Volumes.Any(volume => string.Equals(key, $"existingClaim.{volume.Id}", StringComparison.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        var scoped = Reeve.Workloads.Domain.DesiredSpec.WorkloadDeploymentParameterScope.ForWorkload(
            workload, submitted, workloadKeysToDrop);
        var decoded = scoped;
        var retained = Reeve.Workloads.Core.WorkloadParameterMaskPolicy.RetainMaskedValues(
            prior.ToDictionary(pair => pair.Key, pair => (string?)(pair.Value ?? string.Empty), StringComparer.Ordinal),
            decoded.ToDictionary(pair => pair.Key, pair => (string?)(pair.Value ?? string.Empty), StringComparer.Ordinal));
        var candidate = new Dictionary<string, string?>(prior, StringComparer.Ordinal);
        foreach (var (key, value) in retained)
            candidate[key] = value;
        foreach (var (key, value) in decoded.Where(pair => pair.Value is null))
            candidate[key] = value;
        foreach (var key in workloadKeysToDrop)
            candidate.Remove(key);
        var dropped = workloadKeysToDrop.Where(key => submitted.ContainsKey(key) || prior.ContainsKey(key))
            .ToHashSet(StringComparer.Ordinal);
        return new EffectiveParameters(prior, WithDefaults(workload, candidate), dropped);
    }

    public static IReadOnlyList<WorkloadChange> ChangesByWorkload(
        IEnumerable<WorkloadManifest> workloads,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> priorByWorkload,
        IReadOnlyDictionary<string, string?> incoming,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec,
        IReadOnlySet<string>? onlySuccessfulWorkloads = null)
    {
        var result = new List<WorkloadChange>();
        foreach (var workload in workloads)
        {
            if (onlySuccessfulWorkloads is not null && !onlySuccessfulWorkloads.Contains(workload.Id)) continue;
            var effective = BuildCandidate(workload,
                priorByWorkload.GetValueOrDefault(workload.Id)
                    ?? new Dictionary<string, string?>(StringComparer.Ordinal), incoming, codec);
            result.AddRange(Changes([workload], effective.Prior, effective.Candidate)
                .Select(change => new WorkloadChange(workload.Id, change)));
        }
        return result;
    }

    public static IReadOnlyList<WorkloadChange> Changes(
        IEnumerable<WorkloadManifest> workloads,
        IReadOnlyDictionary<string, EffectiveParameters> candidates,
        IReadOnlySet<string>? onlySuccessfulWorkloads = null)
        => workloads.Where(workload => onlySuccessfulWorkloads is null || onlySuccessfulWorkloads.Contains(workload.Id))
            .Where(workload => candidates.ContainsKey(workload.Id))
            .SelectMany(workload => Changes([workload], candidates[workload.Id].Prior, candidates[workload.Id].Candidate)
                .Select(change => new WorkloadChange(workload.Id, change)))
            .ToArray();

    public static IReadOnlyList<SecretReferenceBindingChange> Changes(
        IEnumerable<WorkloadManifest> workloads,
        IReadOnlyDictionary<string, string?> prior,
        IReadOnlyDictionary<string, string?> incoming)
    {
        var names = PasswordParameterNames(workloads);
        return SecretReferenceMerge.BindingChanges(prior, incoming, StringComparer.Ordinal)
            .Where(change => names.Contains(change.Field))
            .ToArray();
    }

    public static IReadOnlyDictionary<string, string?> WithDefaults(
        WorkloadManifest workload, IReadOnlyDictionary<string, string?> submitted)
    {
        var effective = new Dictionary<string, string?>(submitted, StringComparer.Ordinal);
        foreach (var parameter in workload.Parameters)
            if (!effective.ContainsKey(parameter.Name) && parameter.Default is not null)
                effective[parameter.Name] = parameter.Default;
        return effective;
    }

    public static void ValidateReferences(
        IEnumerable<WorkloadManifest> workloads,
        IReadOnlyDictionary<string, string?> submitted,
        ISecretProviderRegistry providers,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec)
    {
        foreach (var workload in workloads)
        {
            var effective = BuildCandidate(workload,
                new Dictionary<string, string?>(StringComparer.Ordinal), submitted, codec).Candidate;
            var names = PasswordParameterNames([workload]);
            foreach (var pair in effective)
            {
                if (!SecretReferenceParser.IsReference(pair.Value)) continue;
                if (!names.Contains(pair.Key))
                    throw new ArgumentException($"Secret references are only allowed in workload password parameter '{pair.Key}'.", nameof(submitted));
                _ = SecretReferenceBindingPolicy.ValidateReference(pair.Value!, providers);
            }
        }
    }

    private static HashSet<string> PasswordParameterNames(IEnumerable<WorkloadManifest> workloads) => workloads
        .SelectMany(workload => workload.Parameters)
        .Where(parameter => parameter.Type == WorkloadParameterType.Password)
        .Select(parameter => parameter.Name)
        .ToHashSet(StringComparer.Ordinal);
}
