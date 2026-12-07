using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging.Loading;

namespace Reeve.PluginHost.Loading;

internal static class PoolLoadFailures
{
    public static PoolCallException ToCall(PluginLoadException failure) =>
        new(CodeOf(failure.Code), failure.Message, innerException: failure.InnerException);

    public static T Translate<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (PluginLoadException failure)
        {
            throw ToCall(failure);
        }
    }

    private static string CodeOf(string loadCode) => loadCode switch
    {
        PluginLoadCodes.AssemblyNotLoadable => PluginCallCodes.AssemblyNotLoadable,
        PluginLoadCodes.TypeNotFound => PluginCallCodes.TypeNotFound,
        PluginLoadCodes.FactoryFailed => PluginCallCodes.FactoryFailed,
        PluginLoadCodes.HostTypeMissing => PluginCallCodes.HostTypeMissing,
        _ => throw new InvalidOperationException($"The plugin load failure code '{loadCode}' has no pool call code."),
    };
}
