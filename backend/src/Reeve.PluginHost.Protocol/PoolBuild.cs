using System.Reflection;

namespace Reeve.PluginHost.Protocol;

public static class PoolBuild
{
    public static string Current { get; } = Compose(
        typeof(PoolBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        PoolBuildSource.Identity);

    internal static string Compose(string informationalVersion, string sourceIdentity) =>
        informationalVersion.Contains('+', StringComparison.Ordinal)
            ? $"{informationalVersion}.{sourceIdentity}"
            : $"{informationalVersion}+{sourceIdentity}";
}
