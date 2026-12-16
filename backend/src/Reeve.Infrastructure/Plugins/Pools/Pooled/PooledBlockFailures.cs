using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Frames;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Pools.Pooled;

internal static class PooledBlockCodes
{
    public const string PoolLost = "plugin-pool-lost";
    public const string NotPoolHost = "plugin-not-pool-host";
    public const string InputNotCarried = "plugin-block-input-not-carried";
    public const string InputTooLarge = "plugin-block-input-too-large";
    public const string PortNameShared = "plugin-block-port-name-shared";
    public const string OutputTooLarge = "block-output-too-large";
    public const string OutputTypeMismatch = "block-output-type-mismatch";
    public const string ForwardBuildMismatch = "plugin-block-forward-build-mismatch";
    public const string ForwardNotHost = "plugin-block-forward-not-host";
    public const string ForwardHostFenced = "plugin-block-forward-host-fenced";
    public const string ForwardNotTaken = "plugin-block-forward-not-taken";
    public const string ForwardRefused = "plugin-block-forward-refused";
    public const string ForwardFailed = "plugin-block-forward-failed";
    public const string ForwardTimeout = "plugin-block-forward-timeout";
    public const string RevealUnavailable = "plugin-block-reveal-unavailable";
    public const string NestedPlacesTaken = "plugin-block-nested-places-taken";
}

internal sealed class PooledBlockCodedException(string code, string message) : Exception(message), IWorkflowCodedException
{
    public string Code => code;
}

internal sealed class PooledBlockException(string message) : Exception(message);

internal sealed class PooledBlockPoolLostException(string message) : HttpRequestException(message), IWorkflowCodedException
{
    public string Code => PooledBlockCodes.PoolLost;
}

internal static class PooledBlockFailures
{
    public static PooledBlockPoolLostException PoolLost(string blockTypeId) =>
        new($"The pool that runs the block '{blockTypeId}' was lost while the block was executing.");

    public static PooledBlockCodedException InputNotCarried(string blockTypeId, string port) =>
        new(PooledBlockCodes.InputNotCarried, $"The input '{port}' of the block '{blockTypeId}' holds a type that cannot be carried to the pool as JSON.");

    public static PooledBlockCodedException PortNameShared(string blockTypeId, string port) =>
        new(
            PooledBlockCodes.PortNameShared,
            $"The node of the block '{blockTypeId}' has an input and an output both named '{port}', so the input cannot cross to the pool with its own type. Rename one of the node's dynamic ports.");

    public static PooledBlockCodedException OutputTypeMismatch(string blockTypeId, string output) =>
        new(PooledBlockCodes.OutputTypeMismatch, $"The output '{output}' of the block '{blockTypeId}' does not read as its declared port type.");

    public static PooledBlockCodedException NestedPlacesTaken(string blockTypeId, string pluginTypeId) =>
        new(PooledBlockCodes.NestedPlacesTaken, NestedPlacesTakenText(blockTypeId, pluginTypeId, "this replica"));

    public static PoolCallException ForwardedNestedPlacesTaken(string blockTypeId, string pluginTypeId) =>
        new(PooledBlockCodes.NestedPlacesTaken, NestedPlacesTakenText(blockTypeId, pluginTypeId, "the replica that hosts its pool"));

    private static string NestedPlacesTakenText(string blockTypeId, string pluginTypeId, string replica) =>
        $"The block '{blockTypeId}' runs in a workflow that a script started, and every one of the {PoolCallLimits.MaxOutstandingPerOwner} block places of the plugin type '{pluginTypeId}', or of the {PoolCallLimits.MaxOutstandingPerWork} block places all types share, on {replica} is taken, so it was refused instead of waiting for a place that a waiting script may hold. Let fewer runs of the type's blocks wait on a workflow they trigger at the same time.";

    public static PooledBlockCodedException RevealUnavailable() =>
        new(
            PooledBlockCodes.RevealUnavailable,
            "The secret reveal of a block forwarded to the host of its pool could not be completed: the backend that runs the workflow did not answer in time or its answer did not arrive. This reveal and every later reveal of the same execute fail.");

    public static PooledBlockCodedException ForwardTimeout(string blockTypeId) =>
        new(
            PooledBlockCodes.ForwardTimeout,
            $"The block '{blockTypeId}' was forwarded to the host of its pool, which did not finish it within {PooledBlockForwarding.ForwardedBlockBudget.TotalMinutes:0} minutes or whose end was not confirmed. The block may have run.");

    public static PooledBlockCodedException ForwardUnreadable(string blockTypeId) =>
        new(
            PooledBlockCodes.ForwardFailed,
            $"The host of the pool answered the forwarded block '{blockTypeId}' with something that is not a block response. The block may have run.");

    public static Exception Map(PooledPluginCallException exception, string blockTypeId)
    {
        var message = PoolCallLimits.CutMessage(exception.Message);
        if (exception.VerificationProblem is not null)
        {
            return PooledCallFailures.CarriesNoVersion(exception)
                ? new PooledBlockPoolLostException(message)
                : new PooledBlockException(message);
        }

        if (PooledCallFailures.IsNotPoolHost(exception))
        {
            return new PooledBlockCodedException(PooledBlockCodes.NotPoolHost, message);
        }

        if (PooledCallFailures.MetNoPool(exception))
        {
            return new PooledBlockPoolLostException(message);
        }

        if (PooledCallFailures.CarriesNoVersion(exception))
            return PoolLost(blockTypeId);

        return exception.Code switch
        {
            PoolCallCodes.RequestTooLarge => new PooledBlockCodedException(
                PooledBlockCodes.InputTooLarge,
                $"The inputs of the block '{blockTypeId}' do not fit into one pool call of {PoolFrameCodec.MaxFrameBytes} bytes."),
            PoolCallCodes.ResponseTooLarge => new PooledBlockCodedException(
                PooledBlockCodes.OutputTooLarge,
                $"The outputs of the block '{blockTypeId}' do not fit into one pool call of {PoolFrameCodec.MaxFrameBytes} bytes."),
            PoolTypeForwardCodes.RequestTooLarge => new PooledBlockCodedException(PooledBlockCodes.InputTooLarge, message),
            PoolTypeForwardCodes.ResponseTooLarge => new PooledBlockCodedException(PooledBlockCodes.OutputTooLarge, message),
            PoolForwardCodes.BuildMismatch => new PooledBlockCodedException(PooledBlockCodes.ForwardBuildMismatch, message),
            PoolForwardCodes.NotHost => new PooledBlockCodedException(PooledBlockCodes.ForwardNotHost, message),
            PoolForwardCodes.HostFenced => new PooledBlockCodedException(PooledBlockCodes.ForwardHostFenced, message),
            PoolForwardCodes.NotTaken => new PooledBlockCodedException(PooledBlockCodes.ForwardNotTaken, message),
            PoolForwardCodes.Refused => new PooledBlockCodedException(PooledBlockCodes.ForwardRefused, message),
            PoolForwardCodes.Failed => new PooledBlockCodedException(PooledBlockCodes.ForwardFailed, message),
            PooledBlockCodes.NestedPlacesTaken => new PooledBlockCodedException(PooledBlockCodes.NestedPlacesTaken, message),
            BlockFaults.OutputNotCarried => new PooledBlockCodedException(
                PooledBlockCodes.OutputTypeMismatch,
                $"The output '{Data(exception, BlockFaults.OutputKey) ?? "?"}' of the block '{blockTypeId}' cannot be carried as JSON: {message}"),
            BlockFaults.Failed => Failed(exception, message),
            BlockFaults.Unknown or PluginCallCodes.PluginFailed => new PooledBlockException(message),
            _ => new PooledBlockException($"{exception.Code}: {message}"),
        };
    }

    private static Exception Failed(PooledPluginCallException exception, string message)
    {
        var kind = Data(exception, BlockFaults.KindKey);
        var typeName = Data(exception, BlockFaults.ExceptionTypeKey) ?? "Exception";
        return kind switch
        {
            BlockFaults.KindCoded when Data(exception, BlockFaults.WorkflowCodeKey) is { Length: > 0 } code =>
                new PooledBlockCodedException(code, message),
            BlockFaults.KindHttp => new HttpRequestException(message),
            BlockFaults.KindTaskCancelled => new TaskCanceledException(message),
            _ => new PooledBlockException($"{typeName}: {message}"),
        };
    }

    private static string? Data(PooledPluginCallException exception, string key) =>
        exception.Data.TryGetValue(key, out var value) ? value : null;
}
