using System.Reflection;

namespace Reeve.PluginHost.Protocol.Plugins;

public static class PluginAssemblyVersion
{
    public static string? Of(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? assembly.GetName().Version?.ToString();
}
