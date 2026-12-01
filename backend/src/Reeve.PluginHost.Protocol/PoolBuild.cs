using System.Reflection;

namespace Reeve.PluginHost.Protocol;

public static class PoolBuild
{
    public static string Current { get; } =
        typeof(PoolBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
}
