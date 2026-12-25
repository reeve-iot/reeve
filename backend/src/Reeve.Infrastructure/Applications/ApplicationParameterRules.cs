using Reeve.Infrastructure.Workloads;
using Reeve.Workloads.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Applications;

public static class ApplicationParameterRules
{
    private const string SingleCopy = "1";

    public static string? Refusal(string? typeId, IReadOnlyDictionary<string, string?> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var notOffered = values
            .Where(pair => pair.Value is { Length: > 0 } and not SingleCopy
                && NotOfferedWorkloadSurface.NotOffered.Contains(pair.Key)
                && !IsPoolReplicas(typeId, pair.Key))
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        if (notOffered is not null)
        {
            return $"'{notOffered}' is not a parameter Reeve offers: an application runs one copy of each workload. Leave it out.";
        }

        return typeId switch
        {
            MediaPlaneApplication.TypeId => MediaPlaneParameterRules.Refusal(values),
            PluginPoolApplication.TypeId => PluginPoolParameterRules.Refusal(values),
            _ => null,
        };
    }

    private static bool IsPoolReplicas(string? typeId, string name)
        => string.Equals(typeId, PluginPoolApplication.TypeId, StringComparison.Ordinal)
            && string.Equals(name, WorkloadParameterResolver.ReplicasParameterName, StringComparison.Ordinal);
}
