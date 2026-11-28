using System.Reflection;

namespace Reeve.Infrastructure.Plugins;

public static class HostVersion
{
    public static string Current { get; } = Resolve();

    private static string Resolve()
    {
        var asm = typeof(HostVersion).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
            ?? asm.GetName().Version?.ToString()
            ?? "0.0.0";
    }
}
