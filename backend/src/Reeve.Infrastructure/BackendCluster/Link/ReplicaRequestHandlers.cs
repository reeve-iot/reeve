using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.BackendCluster.Link;

internal sealed partial class ReplicaRequestHandlers(
    IEnumerable<ReplicaRequestRoute> routes, IServiceScopeFactory scopes, ILogger<ReplicaRequestHandlers> logger)
{
    private readonly Dictionary<string, ReplicaRequestRoute> byRequest = routes.ToDictionary(route => route.Request);

    public Task<string?> AnswerAsync(string request, string json) => Task.Run(async () =>
    {
        if (!byRequest.TryGetValue(request, out var route))
        {
            LogNoHandler(logger, request);
            return null;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await route.Answer(scope.ServiceProvider, json).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogHandlerFailed(logger, exception, request);
            return null;
        }
    });

    [LoggerMessage(Level = LogLevel.Warning, Message = "A replica asked for {Request} and this replica has no handler for it.")]
    private static partial void LogNoHandler(ILogger logger, string request);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The handler of the replica request {Request} failed.")]
    private static partial void LogHandlerFailed(ILogger logger, Exception exception, string request);
}

internal sealed record ReplicaRequestRoute(string Request, Func<IServiceProvider, string, Task<string?>> Answer)
{
    public static string NameOf<TRequest>() => typeof(TRequest).FullName!;

    public static ReplicaRequestRoute To<THandler, TRequest, TAnswer>()
        where THandler : class, IReplicaRequestHandler<TRequest, TAnswer> =>
        new(NameOf<TRequest>(), async (scope, json) =>
        {
            var request = JsonSerializer.Deserialize<TRequest>(json, ClusterBus.JsonOptions)!;
            var answer = await scope.GetRequiredService<THandler>().HandleAsync(request, CancellationToken.None).ConfigureAwait(false);
            return JsonSerializer.Serialize(answer, ClusterBus.JsonOptions);
        });
}
