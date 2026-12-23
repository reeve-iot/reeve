namespace Reeve.PluginHost.Tests.NativePlugins;

internal static class NativeTestTools
{
    public static string Launcher { get; } = Path.Combine(AppContext.BaseDirectory, "native", "reeve-launch");

    public static string Plugin { get; } = Path.Combine(AppContext.BaseDirectory, "native", "plugin");

    public static string WithoutCloseRange { get; } = Path.Combine(AppContext.BaseDirectory, "native", "without-close-range");

    public static string LeavesItsGroup { get; } = Path.Combine(AppContext.BaseDirectory, "native", "leaves-its-group");
}
