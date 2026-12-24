using Microsoft.Extensions.Logging;
using Reeve.PluginPackaging.Declarations;

namespace Reeve.PluginHost.Loading;

internal interface IPluginBuild
{
    PluginTypeDescriptor Describe(string entryPath, string pluginTypeId);

    IPluginCode Open(string entryPath, string name, ILogger logger);
}
