using Reeve.Domain.Permissions;

namespace Reeve.Domain.Alerts;

public static class AlertAccess
{
    public static IReadOnlyCollection<string> RealtimePermissionCodes { get; } = AlertKindCatalog.All.Values
        .Select(kind => kind.ViewPermission)
        .Append(PermissionCodes.HomeManage)
        .Append(PermissionCodes.IntegrationsManage)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    public static IReadOnlySet<string> SubjectViewPermissions(params AlertSubjectType[] subjects) => AlertKindCatalog.All.Values
        .Where(kind => kind.SubjectType is { } subject && subjects.Contains(subject))
        .Select(kind => kind.ViewPermission)
        .ToHashSet(StringComparer.Ordinal);

    public static bool MayView(string kind, IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.TryGetValue(kind, out var definition) && permissions.Contains(definition.ViewPermission);

    public static bool MayAct(string kind, IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.TryGetValue(kind, out var definition) && permissions.Contains(definition.ActPermission);

    public static IReadOnlyList<string> ViewableKinds(IReadOnlySet<string> permissions) =>
        AlertKindCatalog.All.Values.Where(kind => permissions.Contains(kind.ViewPermission)).Select(kind => kind.Code).Order(StringComparer.Ordinal).ToArray();
}
