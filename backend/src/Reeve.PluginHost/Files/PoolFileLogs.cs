using Microsoft.Extensions.Logging;

namespace Reeve.PluginHost.Files;

internal static partial class PoolFileLogs
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Fetched the files of the plugin '{PluginTypeId}' into '{DirectoryName}': {Files} files, {Bytes} bytes, {ElapsedMilliseconds} ms.")]
    public static partial void Fetched(ILogger logger, string pluginTypeId, string directoryName, int files, long bytes, long elapsedMilliseconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The files of the plugin '{PluginTypeId}' are not usable: {Reason}")]
    public static partial void Failed(ILogger logger, Exception? exception, string pluginTypeId, string reason);
}
