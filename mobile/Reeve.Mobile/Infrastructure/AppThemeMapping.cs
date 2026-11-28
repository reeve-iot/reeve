using Reeve.Mobile.Core.Abstractions;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace Reeve.Mobile.Infrastructure;

internal static class AppThemeMapping
{
    public static AppTheme ToAppTheme(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Light => AppTheme.Light,
        AppThemePreference.System => AppTheme.Unspecified,
        _ => AppTheme.Dark,
    };

    public static void Apply(AppThemePreference preference)
    {
        if (MauiApplication.Current is { } app)
        {
            app.UserAppTheme = ToAppTheme(preference);
        }
    }
}
