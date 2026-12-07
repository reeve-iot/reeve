using Reeve.PluginPackaging;

namespace Reeve.Application.Versioning;

public interface IAppVersionProvider
{
    string InformationalVersion { get; }

    SemVer Version { get; }
}
