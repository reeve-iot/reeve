using System.Reflection;
using Reeve.PluginAbstractions;

namespace Reeve.PluginDev;

internal static class ToolSdkVersion
{
    public static string? Current { get; } =
        typeof(IPluginFactory).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
}
