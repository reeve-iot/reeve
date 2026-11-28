using Microsoft.Maui.Controls.Shapes;

namespace Reeve.Mobile.Controls;

using Application = Microsoft.Maui.Controls.Application;

internal static class SheetIconLookup
{
    public static Geometry? Find(string? key)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return null;
        }

        if (!string.IsNullOrEmpty(key) && resources.TryGetValue(key, out var found) && found is Geometry geometry)
        {
            return geometry;
        }

        return resources.TryGetValue("IconUnknown", out var unknown) ? unknown as Geometry : null;
    }
}
