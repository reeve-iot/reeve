using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.PluginHost.Storage;

internal static class PoolStorageFaults
{
    public const string ClosedStreamMessage = "The host closed this storage stream: it was unused for too long or the instance was restarted.";

    public static bool IsHostFailure(Exception exception) => exception is HostCallFailedException or HostLimitReachedException;

    public static Exception ToPluginException(Exception exception) =>
        exception switch
        {
            HostCallFailedException { Code: StorageFaultCodes.MigrationInProgress } failure => new ObjectStorageMigrationInProgressException(failure.Detail),
            HostCallFailedException { Code: StorageFaultCodes.Unavailable } failure => new ObjectStorageUnavailableException(failure.Detail, failure),
            HostCallFailedException { Code: HandleCodes.Unknown } => new StorageStreamClosedException(),
            HostLimitReachedException limit => new IOException(limit.Message, limit),
            HostCallFailedException { Code: HandleCodes.Busy } failure => new StorageHandleBusyException(failure.Detail),
            _ => exception,
        };
}

internal sealed class StorageStreamClosedException() : IOException(PoolStorageFaults.ClosedStreamMessage);

internal sealed class StorageHandleBusyException(string message) : InvalidOperationException(message);
