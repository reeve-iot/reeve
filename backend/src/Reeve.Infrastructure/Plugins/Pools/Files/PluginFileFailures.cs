using Reeve.Application.Plugins;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.Infrastructure.Plugins.Pools.Files;

internal static class PluginFileFailures
{
    public static PluginFilesUnreadableException BuildCannotBeListed() =>
        new("The files of the plugin build cannot be listed. The backend's log names the directory.");

    public static PluginFilesUnreadableException BuildRefused(string problem) =>
        new($"The plugin build cannot be listed for a pool: {problem}");

    public static PluginFilesUnreadableException FileCannotBeRead(string pathInBuild) =>
        new($"The file '{pathInBuild}' of the plugin build cannot be read. The backend's log names its location.");

    public static PluginFilesUnreadableException PathTooLong(string pathInBuild) =>
        new($"The build holds a file whose path is longer than {PluginFilesLimits.MaxPathChars} characters: '{pathInBuild}'. Shorten the path and publish the plugin again.");

    public static PluginFilesUnreadableException NoEntry(string entryPathInBuild) =>
        new($"The entry assembly '{entryPathInBuild}' is not among the files of the plugin build.");

    public static PluginFilesUnreadableException ListTooLarge() =>
        new($"The list of the plugin build's files is larger than {PluginFilesLimits.MaxListBytes} bytes. Publish the plugin with fewer or shorter-named files.");

    public static PoolCallException NotServedToPool() =>
        new(PluginFilesCodes.NotOffered, "The plugin build is not one this replica serves to this pool.");

    public static PoolCallException UnreadableForPool(string pathInBuild) =>
        UnreadableForPool(FileCannotBeRead(pathInBuild));

    public static PoolCallException UnreadableForPool(PluginFilesUnreadableException failure) =>
        new(PluginFilesCodes.Unreadable, failure.Message);
}
