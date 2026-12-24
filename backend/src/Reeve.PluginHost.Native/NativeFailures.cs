using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.PluginHost.Facade;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Storage;
using Reeve.PluginNative;
using ReeveWorkflow.Abstractions;

namespace Reeve.PluginHost.Native;

internal static class NativeFailures
{
    public static NativeError Of(Exception exception) => exception switch
    {
        LibraryException failure => new NativeError(failure.Code, failure.Message),
        NativeFailure failure => failure.Error,
        PluginPermissionDeniedException denied => With(NativeErrorCodes.PermissionDenied, denied, new PermissionDeniedDetails(denied.Code, denied.Detail)),
        PeerPluginNotAvailableException => Plain(NativeErrorCodes.PeerNotAvailable, exception),
        PeerPluginAmbiguousException ambiguous => With(NativeErrorCodes.PeerAmbiguous, ambiguous, new PeerAmbiguousDetails(ambiguous.PluginTypeId, ambiguous.MatchCount)),
        PeerInvokeException => Plain(NativeErrorCodes.PeerFailed, exception),
        PluginHolderUnavailableException unavailable => With(NativeErrorCodes.ConnectionUnavailable, unavailable, new ConnectionUnavailableDetails(unavailable.ResourceId, unavailable.Reason)),
        PluginHolderCallUnconfirmedException => Plain(NativeErrorCodes.ConnectionUnconfirmed, exception),
        PluginHolderCallFailedException failed => With(NativeErrorCodes.ConnectionFailed, failed, new ConnectionFailedDetails(failed.ResourceId, failed.ReasonCode)),
        WorkflowStartRefusedException refused => With(NativeErrorCodes.WorkflowRefused, refused, new WorkflowRefusedDetails(refused.WorkflowId, refused.Reason, VersionOf(refused))),
        WorkflowParkedException parked => With(NativeErrorCodes.WorkflowParked, parked, new WorkflowParkedDetails(parked.WorkflowId, parked.ExecutionId)),
        ObjectStorageMigrationInProgressException => Plain(NativeErrorCodes.StorageMigrating, exception),
        ObjectStorageUnavailableException => Plain(NativeErrorCodes.StorageUnavailable, exception),
        StorageStreamClosedException => Plain(NativeErrorCodes.StorageHandleClosed, exception),
        HostLimitReachedException limit => LimitReached(limit),
        IOException { InnerException: HostLimitReachedException limit } => LimitReached(limit),
        CryptographicException => Plain(NativeErrorCodes.CryptographyFailed, exception),
        ObjectDisposedException => Plain(NativeErrorCodes.InvalidState, exception),
        NotSupportedException => Plain(NativeErrorCodes.NotSupported, exception),
        ArgumentException => Plain(NativeErrorCodes.InvalidArgument, exception),
        InvalidOperationException => Plain(NativeErrorCodes.InvalidOperation, exception),
        TimeoutException or PoolCallException { Code: PoolCallCodes.DeadlineExceeded } => Plain(NativeErrorCodes.Timeout, exception),
        OperationCanceledException => Plain(NativeErrorCodes.Cancelled, exception),
        _ when IsDefect(exception) => Plain(NativeErrorCodes.Internal, exception),
        IWorkflowCodedException coded => With(
            NativeErrorCodes.Failed,
            exception,
            new BlockFailureDetails { Kind = BlockFailureKind.Coded, WorkflowCode = coded.Code, ExceptionType = exception.GetType().Name }),
        _ => Plain(NativeErrorCodes.Failed, exception),
    };

    public static int StatusOf(Exception exception) => exception switch
    {
        LibraryException failure => failure.Status,
        ObjectDisposedException => NativeStatus.InvalidState,
        _ when IsDefect(exception) => NativeStatus.Internal,
        _ => NativeStatus.Failed,
    };

    public static Exception ToException(NativeError error) => error.Code switch
    {
        NativeErrorCodes.NotSupported => new NotSupportedException(error.Message),
        NativeErrorCodes.InvalidArgument => new ArgumentException(error.Message),
        NativeErrorCodes.InvalidOperation => new InvalidOperationException(error.Message),
        NativeErrorCodes.Timeout => new TimeoutException(error.Message),
        NativeErrorCodes.Cancelled => new OperationCanceledException(error.Message),
        NativeErrorCodes.PermissionDenied when Details<PermissionDeniedDetails>(error) is { } denied => new PluginPermissionDeniedException(denied.Permission, denied.Detail),
        NativeErrorCodes.ConnectionUnavailable when Details<ConnectionUnavailableDetails>(error) is { } unavailable => new PluginHolderUnavailableException(unavailable.ResourceId, unavailable.Reason),
        _ => new NativeFailure(error.Code, error.Message, error.Details),
    };

    public static TDetails? Details<TDetails>(NativeError error)
        where TDetails : class
    {
        try
        {
            return error.Details is { } details ? NativeJson.Read<TDetails>(details.GetRawText()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsDefect(Exception exception) =>
        exception is SocketException or NullReferenceException or InvalidCastException or IndexOutOfRangeException or KeyNotFoundException or OutOfMemoryException;

    private static NativeError Plain(string code, Exception exception) => new(code, exception.Message);

    private static NativeError LimitReached(HostLimitReachedException reached) =>
        reached.Resource is { } resource && int.TryParse(reached.Limit, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            ? With(NativeErrorCodes.LimitReached, reached, new LimitReachedDetails(resource, limit))
            : Plain(NativeErrorCodes.LimitReached, reached);

    private static NativeError With<TDetails>(string code, Exception exception, TDetails details) =>
        NativeFailure.With(code, exception.Message, details).Error;

    private static WorkflowRefusedVersion? VersionOf(WorkflowStartRefusedException refused) =>
        refused is WorkflowVersionRefusedException version
            ? new WorkflowRefusedVersion(version.RefusedWorkflowId, version.RefusedVersionId, version.Problems)
            : null;
}
