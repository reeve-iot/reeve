using Reeve.Application.Secrets;

namespace Reeve.Infrastructure.Secrets;

public static class RequireSecretReferencesPolicy
{
    public static void ValidateWorkflowSecretProtection(bool required, ISecretProviderRegistry providers)
    {
        if (!required || providers.Providers.Count == 0) return;
        throw new ArgumentException("This deployment requires secret header values to use a configured secret reference.");
    }

    public static void ValidateWorkloadParameters(
        IEnumerable<Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest> workloads,
        IReadOnlyDictionary<string, string?> submitted,
        IReadOnlyDictionary<string, string?>? prior,
        bool required,
        ISecretProviderRegistry providers)
    {
        if (!required || providers.Providers.Count == 0) return;
        var passwordNames = workloads
            .SelectMany(workload => workload.Parameters)
            .Where(parameter => parameter.Type == Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.Password)
            .Select(parameter => parameter.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var pair in submitted)
        {
            if (!passwordNames.Contains(pair.Key) || string.IsNullOrEmpty(pair.Value) || pair.Value == "***"
                || SecretReferenceParser.IsReference(pair.Value)) continue;
            if (prior is not null && prior.TryGetValue(pair.Key, out var oldValue)
                && string.Equals(oldValue, pair.Value, StringComparison.Ordinal)) continue;
            throw new ArgumentException("This deployment requires workload password parameters to use a configured secret reference.");
        }
    }

    public static void ValidateSubmittedValues(
        IReadOnlyDictionary<string, string> submitted,
        IReadOnlyCollection<string> secretFields,
        bool required,
        ISecretProviderRegistry providers,
        IReadOnlyDictionary<string, string>? prior = null,
        IReadOnlyDictionary<string, string>? priorReadable = null)
    {
        if (!required || providers.Providers.Count == 0) return;
        var names = new HashSet<string>(secretFields, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in submitted)
        {
            if (!names.Contains(pair.Key) || pair.Value.Length == 0 || pair.Value == "***"
                || SecretReferenceParser.IsReference(pair.Value)) continue;
            if (prior is not null && prior.TryGetValue(pair.Key, out var oldValue)
                && string.Equals(oldValue, pair.Value, StringComparison.Ordinal)) continue;
            if (priorReadable is not null && priorReadable.TryGetValue(pair.Key, out var readableValue)
                && string.Equals(readableValue, pair.Value, StringComparison.Ordinal)) continue;
            throw new ArgumentException("This deployment requires password and sensitive fields to use a configured secret reference.");
        }
    }
}
