using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Plugins.Cluster.HolderCalls;

internal static class ForwardedPluginCall
{
    public const string ForwardedAgain = "forwarded-again";
    public const string NotSupported = "not-supported";
    public const string InvalidArgument = "invalid-argument";
    public const string Timeout = "timeout";
    public const string Error = "error";

    private static readonly AsyncLocal<bool> running = new();

    public static bool IsRunning => running.Value;

    public static async Task RunAsync(IInputPlugin plugin, PluginHolderCall call, CancellationToken cancellationToken)
    {
        running.Value = true;
        await call.InvokeAsync(plugin, cancellationToken).ConfigureAwait(false);
    }

    public static string ReasonOf(Exception exception) => exception switch
    {
        PluginHolderUnavailableException => ForwardedAgain,
        NotSupportedException => NotSupported,
        ArgumentException => InvalidArgument,
        PooledPluginCallException { Code: PluginCallCodes.PluginForwardedAgain } => ForwardedAgain,
        PooledPluginCallException { Code: PluginCallCodes.PluginArgumentInvalid } => InvalidArgument,
        TimeoutException or OperationCanceledException { InnerException: TimeoutException } => Timeout,
        _ => Error,
    };
}
