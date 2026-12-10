using System.Reflection;

namespace Reeve.PluginHost.Protocol;

public static class PoolBuild
{
    public const int MaxPrintableLength = 128;

    public static string Current { get; } = Compose(
        typeof(PoolBuild).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
        PoolBuildSource.Identity);

    public static string Compose(string informationalVersion, string sourceIdentity) =>
        informationalVersion.Contains('+', StringComparison.Ordinal)
            ? $"{informationalVersion}.{sourceIdentity}"
            : $"{informationalVersion}+{sourceIdentity}";

    public static string Printable(string build) => PoolPrintable.Cut(build, MaxPrintableLength);
}
