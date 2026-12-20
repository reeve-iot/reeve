using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Files;

internal static class PoolFileFailures
{
    private const string RestartAdvice = "Restart the pool to fetch its files again.";

    public static PoolCallException NoDigest(string pluginTypeId) =>
        Unavailable($"The backend named no files digest for the plugin '{pluginTypeId}'. This pool runs a plugin only from the files it fetched from the backend.");

    public static PoolCallException FetchFailed(string pluginTypeId, Exception cause) =>
        Unavailable($"The files of the plugin '{pluginTypeId}' could not be fetched from the backend: {Reason(cause)}", cause);

    public static PoolCallException CopyNotWritten(string pluginTypeId, Exception cause) =>
        Unavailable($"The files of the plugin '{pluginTypeId}' could not be written to this pool's files directory. Check the free space of the directory {PoolConnectSettings.FilesDirectoryVariable} names. A restart of the pool empties that directory.", cause);

    public static PoolCallException FetchedFileDiffers(string pluginTypeId, string pathInBuild) =>
        Unavailable($"The file '{pathInBuild}' of the plugin '{pluginTypeId}' does not match its listed size or hash as fetched from the backend.");

    public static PoolCallException ListRefused(string pluginTypeId, string problem) =>
        Unavailable($"The file list of the plugin '{pluginTypeId}' is refused: {problem}");

    public static PoolCallException ListNotABuild(string pluginTypeId) =>
        ListRefused(pluginTypeId, "it is not the listing of a build: a hash or a path is malformed, or the entries are not in the order of the paths' UTF-8 bytes.");

    public static PoolCallException ListNotTheNamedBuild(string pluginTypeId) =>
        ListRefused(pluginTypeId, "the files it lists do not make the digest the backend named for this build.");

    public static PoolCallException PathNotAccepted(string pluginTypeId, int entryNumber) =>
        ListRefused(pluginTypeId, $"entry {entryNumber} names a path this pool does not accept.");

    public static PoolCallException CopyDiffers(string pluginTypeId, string pathInBuild) =>
        Unavailable($"The file '{pathInBuild}' in this pool's copy of the plugin '{pluginTypeId}' is missing or no longer matches its listed size and hash. {RestartAdvice}");

    public static PoolCallException CopyUnreadable(string pluginTypeId) =>
        Unavailable($"This pool's copy of the plugin '{pluginTypeId}' cannot be read in full. {RestartAdvice}");

    public static PoolCallException CopyHoldsUnlistedFile(string pluginTypeId, string pathInBuild) =>
        Unavailable($"The file '{pathInBuild}' in this pool's copy of the plugin '{pluginTypeId}' is not one of the plugin's files; it was written there after the files were fetched. A pool runs a plugin only from the files of its build. If the plugin writes beside its assembly, use a release that does not. A restart of the pool fetches a clean copy.");

    public static PoolCallException EntryNotListed(string pluginTypeId) =>
        Unavailable($"The entry assembly of the plugin '{pluginTypeId}' is not among the files fetched for it.");

    public static string Reason(Exception exception) => exception switch
    {
        PoolCallException call => $"{call.Code}: {PoolCallLimits.CutMessage(call.Message)}",
        OperationCanceledException => "the fetch was cancelled",
        _ => $"the fetch failed ({exception.GetType().Name})",
    };

    private static PoolCallException Unavailable(string message, Exception? cause = null) =>
        new(PluginCallCodes.FilesUnavailable, message, innerException: cause);
}
