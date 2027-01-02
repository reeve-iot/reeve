
namespace Reeve.Domain.Alerts;

public static class AlertAccess
{
    public static bool MayView(string kind, IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.TryGetValue(kind, out var definition) && permissions.Contains(definition.ViewPermission);

    public static bool MayAct(string kind, IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.TryGetValue(kind, out var definition) && permissions.Contains(definition.ActPermission);

    public static IReadOnlyList<string> ViewableKinds(IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.Values.Where(kind => permissions.Contains(kind.ViewPermission)).Select(kind => kind.Code).Order(StringComparer.Ordinal).ToArray();
}
