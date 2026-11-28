namespace Reeve.Domain.Alerts;

public static class StatusBoxCatalog
{
    private static readonly IReadOnlyDictionary<string, AlertBox> Areas = new Dictionary<string, AlertBox>(StringComparer.Ordinal)
    {
        ["cluster"] = AlertBox.Cluster,
        ["delivery"] = AlertBox.Cluster,
        ["plugins"] = AlertBox.PluginsAndWorkloads,
        ["workloads"] = AlertBox.PluginsAndWorkloads,
        ["gateway"] = AlertBox.PluginsAndWorkloads,
        ["roll"] = AlertBox.PluginsAndWorkloads,
        ["version"] = AlertBox.PluginsAndWorkloads,
        ["automations"] = AlertBox.AutomationsAndDevices,
        ["devices"] = AlertBox.AutomationsAndDevices,
        ["secrets"] = AlertBox.Security,
        ["security"] = AlertBox.Security,
        ["certificates"] = AlertBox.Security,
        ["egress"] = AlertBox.Security,
    };

    public static bool IsKnown(string boxId) => Areas.ContainsKey(boxId);

    public static AlertBox AreaOf(string boxId) =>
        Areas.TryGetValue(boxId, out var area) ? area : throw new ArgumentException($"'{boxId}' is not a box of the status page.", nameof(boxId));

    public static IReadOnlyList<AlertKindDefinition> KindsOf(string boxId) =>
        AlertKindCatalog.All.Values.Where(kind => string.Equals(kind.BoxId, boxId, StringComparison.Ordinal)).ToArray();
}
