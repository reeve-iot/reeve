using Reeve.Infrastructure.Plugins.Pools.Pooled;

namespace Reeve.Infrastructure.Plugins.Cluster.PoolForward;

public static class PoolForwardRefusals
{
    public static async Task RunAsync(Func<Task> call, Func<PooledPluginCallException, Exception> refuse)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (PoolForwardCodes.RanNothing(exception.Code))
        {
            throw refuse(exception);
        }
    }

    public static async Task<TResult> RunAsync<TResult>(Func<Task<TResult>> call, Func<PooledPluginCallException, Exception> refuse)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (PooledPluginCallException exception) when (PoolForwardCodes.RanNothing(exception.Code))
        {
            throw refuse(exception);
        }
    }
}
