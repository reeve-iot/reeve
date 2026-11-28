using System.Text.Json;
using Reeve.Contracts;
using Reeve.Contracts.Devices;

namespace Reeve.Mobile.Core.Devices;

public enum ViewMode
{
    Basic,
    Advanced,
}

public static class DeviceVisibility
{
    public const string ViewModeKey = "viewMode";

    public static ViewMode ResolveViewMode(IReadOnlyDictionary<string, object?>? customProperties)
    {
        if (customProperties is null || !customProperties.TryGetValue(ViewModeKey, out var raw))
        {
            return ViewMode.Basic;
        }

        var text = raw switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null,
        };

        return string.Equals(text, "advanced", StringComparison.Ordinal) ? ViewMode.Advanced : ViewMode.Basic;
    }

    public static bool IsInfrastructure(DeviceCategory category) =>
        category is DeviceCategory.Coordinator or DeviceCategory.Unknown;

    public static bool IsHiddenInBasic(DeviceCategory category) =>
        IsInfrastructure(category) || category is DeviceCategory.Presence;

    public static bool IsShown(TypedDeviceSummaryResponse device, ViewMode mode)
    {
        ArgumentNullException.ThrowIfNull(device);

        var visibility = device.BasicTilePreferences?.Visibility;
        if (visibility == BasicTileVisibility.Shown)
        {
            return true;
        }

        var category = DeviceCategories.Of(device.DeviceType);
        if (mode == ViewMode.Advanced)
        {
            return !IsInfrastructure(category);
        }

        return visibility != BasicTileVisibility.Hidden && !IsHiddenInBasic(category);
    }
}
