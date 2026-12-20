namespace Reeve.Infrastructure.Plugins.Runtime;

internal static class PluginVersionText
{
    internal static string? WithoutBuildMetadata(string? version)
    {
        var plus = version?.IndexOf('+') ?? -1;
        return plus < 0 ? version : version![..plus];
    }
}
