using Reeve.Application.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

internal static class InstanceReloadCodes
{
    public const string NotFound = "reload_not_found";

    public const string Deleting = "reload_deleting";

    public const string Forbidden = "reload_forbidden";

    public const string NotRunning = "reload_not_running";

    public static bool IsRefusal(PooledPluginCallException exception) =>
        exception.Code is NotFound or Deleting or Forbidden or NotRunning || PoolForwardCodes.RanNothing(exception.Code);

    public static Exception Refusal(PooledPluginCallException exception, Guid instanceId) => exception.Code switch
    {
        NotFound => new PluginInstanceNotFoundException(instanceId),
        Deleting => new PluginInstanceDeletingException(instanceId),
        Forbidden => new UnauthorizedAccessException(exception.Message),
        NotRunning => new PluginInstanceNotReloadableException(exception.Message),
        _ => new PluginInstanceForwardRefusedException(exception.Code, exception.Message),
    };
}
