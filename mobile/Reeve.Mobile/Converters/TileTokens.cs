using System.Collections.Concurrent;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Converters;

internal static class TileTokens
{
    private static readonly ConcurrentDictionary<(string Token, string Theme), SolidColorBrush> BrushCache = new();

    private static string ThemeSuffix() =>
        MauiApplication.Current?.RequestedTheme == AppTheme.Light ? "Light" : "Dark";

    public static Color Color(string token)
    {
        var key = token + ThemeSuffix();
        if (MauiApplication.Current?.Resources.TryGetValue(key, out var v) == true && v is Color c)
        {
            return c;
        }

        return Colors.Gray;
    }

    public static SolidColorBrush Brush(string token) =>
        BrushCache.GetOrAdd((token, ThemeSuffix()), static k => new SolidColorBrush(Color(k.Token)));

    internal static void InvalidateCache() => BrushCache.Clear();
}
