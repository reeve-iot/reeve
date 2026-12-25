using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Lifecycle;

internal static class DescribeFaults
{
    private static readonly HashSet<string> Judging =
    [
        PluginCallCodes.AssemblyNotLoadable,
        PluginCallCodes.TypeNotFound,
        PluginCallCodes.FactoryFailed,
        PluginCallCodes.HostTypeMissing,
        PluginCallCodes.PluginFailed,
        PluginCallCodes.PythonUnfit,
        PoolCallCodes.ResponseTooLarge,
        PoolCallCodes.MalformedResponse,
    ];

    public static bool Judges(string code) => Judging.Contains(code);
}
