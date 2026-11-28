namespace Reeve.Application.Plugins;

public sealed class PluginWorkloadConsentNotCoveredException(string pluginTypeId, IReadOnlyList<string> uncovered, string? detail)
    : Exception(DescribeRefusal(pluginTypeId, uncovered, detail))
{
    public const string Reason = "workload_consent_not_covered";

    public string PluginTypeId { get; } = pluginTypeId;

    public IReadOnlyList<string> Uncovered { get; } = uncovered;

    private static string DescribeRefusal(string pluginTypeId, IReadOnlyList<string> uncovered, string? detail)
    {
        var what = uncovered.Count > 0 ? string.Join("; ", uncovered) : detail ?? "the deployment parameters cannot be applied";
        return $"The plugin instance was not created: its deployment parameters need more than the consent recorded for "
            + $"'{pluginTypeId}' covers ({what}). Create the instance without these parameters, then change them on its "
            + "deployment tab, where widening the consent is approved.";
    }
}
