using System.Reflection;
using Reeve.Application.Versioning;
using Reeve.PluginPackaging;

namespace Reeve.Infrastructure.Versioning;

public sealed class AppVersionProvider : IAppVersionProvider
{
    public AppVersionProvider()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppVersionProvider).Assembly;
        InformationalVersion =
            asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
            ?? asm.GetName().Version?.ToString()
            ?? "0.0.0";

        Version = SemVer.TryParse(InformationalVersion, out var parsed) ? parsed : new SemVer(0, 0, 0);
    }

    public string InformationalVersion { get; }

    public SemVer Version { get; }
}
