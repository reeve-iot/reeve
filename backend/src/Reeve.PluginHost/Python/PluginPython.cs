using Reeve.PluginHost.NativePlugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Python;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginPackaging;

namespace Reeve.PluginHost.Python;

internal static class PluginPython
{
    public static async Task<string?> HomeForAsync(NativePluginFile file, NativePluginSettings settings, CancellationToken cancellationToken)
    {
        if (file.Python is not { } needed)
        {
            return null;
        }

        var installed = settings.Python is { } python ? await InstalledAsync(python, cancellationToken).ConfigureAwait(false) : null;
        var plugin = new PythonPlugin(file.PluginTypeId, file.Version, needed);
        var refusal = installed is null
            ? PythonFit.RefusalBySetting(plugin, settings.PoolId, null)
            : PythonFit.RefusalByVersion(plugin, settings.PoolId, installed.Version);
        return refusal is null ? installed?.Home : throw new PoolCallException(PluginCallCodes.PythonUnfit, refusal);
    }

    private static async Task<PythonInstallation> InstalledAsync(PythonRuntime python, CancellationToken cancellationToken)
    {
        try
        {
            return await python.ForPluginAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PythonInstallException exception)
        {
            throw new PoolCallException(PoolCallCodes.HandlerFailed, exception.Message, innerException: exception);
        }
    }
}
