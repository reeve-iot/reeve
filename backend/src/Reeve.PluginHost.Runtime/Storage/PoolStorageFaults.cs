using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;

namespace Reeve.PluginHost.Storage;

internal static class PoolStorageFaults
{
    public const string ClosedStreamMessage = "The host closed this storage stream: it was unused for too long, its binding ended or its backend replica is gone. Repeat the transfer.";

    public const string UnconfirmedCommitMessage = "The upload was sent and its end was not confirmed; it is not known whether the object was stored.";

    public static bool IsHostFailure(Exception exception) => exception is HostCallFailedException or HostLimitReachedException;

    public static Exception? OfTransfer(Exception exception) =>
        exception switch
        {
            HostCallFailedException { Code: PoolCallCodes.SessionEnded or PluginCallCodes.InstanceUnknown } => new StorageStreamClosedException(exception),
            TimeoutException => new IOException("The storage did not answer in time and the transfer was cut. Repeat the transfer.", exception),
            _ when IsHostFailure(exception) => ToPluginException(exception),
            _ => null,
        };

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

internal sealed class StorageStreamClosedException(Exception? cause = null) : IOException(PoolStorageFaults.ClosedStreamMessage, cause);

internal sealed class StorageHandleBusyException(string message) : InvalidOperationException(message);
