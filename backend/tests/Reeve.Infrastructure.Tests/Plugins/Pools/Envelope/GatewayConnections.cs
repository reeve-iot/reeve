using System.Collections.Concurrent;
using Microsoft.AspNetCore.Connections;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class GatewayConnections
{
    private readonly ConcurrentDictionary<string, Task> open = new(StringComparer.Ordinal);

    public void Observe(IConnectionBuilder connections) =>
        connections.Use(next => async context =>
        {
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            open[context.ConnectionId] = closed.Task;
            try
            {
                await next(context);
            }
            finally
            {
                open.TryRemove(context.ConnectionId, out _);
                closed.SetResult();
            }
        });

    public Task NextClosed() => Task.WhenAny(open.Values);
}
