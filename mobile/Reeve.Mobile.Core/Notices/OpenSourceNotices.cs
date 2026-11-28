namespace Reeve.Mobile.Core.Notices;

public sealed record OpenSourceNotice(string Name, string Licence);

public static class OpenSourceNotices
{
    public static IReadOnlyList<OpenSourceNotice> All { get; } =
    [
        new("AndroidX libraries (Xamarin.AndroidX bindings)", "Apache License 2.0"),
        new("ASP.NET Core SignalR client", "MIT"),
        new(".NET Community Toolkit (MVVM and MAUI)", "MIT"),
        new(".NET MAUI", "MIT"),
        new("Leaflet", "BSD 2-Clause"),
        new("Microsoft.Extensions.Logging", "MIT"),
        new("Net.Codecrete.QrCodeGenerator", "MIT"),
        new("OpenStreetMap map data", "Open Database Licence 1.0"),
        new("Plugin.Fingerprint", "MIT"),
    ];
}
