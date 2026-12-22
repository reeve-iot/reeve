using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Secrets;

internal sealed partial class RefreshSecretNamesHandler(
    CachedSecretResolver secrets, ILogger<RefreshSecretNamesHandler> logger) : IReplicaRequestHandler<RefreshSecretNames, RefreshedSecretNames>
{
    private const int ReadsAtOnce = 8;

    public async Task<RefreshedSecretNames> HandleAsync(RefreshSecretNames request, CancellationToken ct)
    {
        secrets.RetainReferences(request.Names.ToHashSet(StringComparer.Ordinal));
        var changed = new ConcurrentBag<string>();
        var unresolved = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(
            request.Names,
            new ParallelOptions { MaxDegreeOfParallelism = ReadsAtOnce, CancellationToken = ct },
            async (name, stop) =>
            {
                try
                {
                    var result = await secrets.RefreshAsync([name], stop).ConfigureAwait(false);
                    result.ChangedReferences.ToList().ForEach(changed.Add);
                    result.FailedReferences.ToList().ForEach(failed => unresolved.Add(failed.Reference));
                }
                catch (Exception exception) when (!stop.IsCancellationRequested)
                {
                    LogUnreadable(logger, name, exception.GetType().Name);
                    unresolved.Add(name);
                }
            }).ConfigureAwait(false);
        return new RefreshedSecretNames([.. changed], [.. unresolved]);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secret {Reference} could not be read again ({Failure}); its last value stays in use.")]
    private static partial void LogUnreadable(ILogger logger, string reference, string failure);
}
