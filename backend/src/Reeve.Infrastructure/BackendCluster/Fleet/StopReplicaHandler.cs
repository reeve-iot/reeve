using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Infrastructure.BackendCluster.Fleet;

public sealed partial class StopReplicaHandler(IHostApplicationLifetime lifetime, TimeProvider time, ILogger<StopReplicaHandler> logger)
    : IReplicaRequestHandler<StopReplica, StopAccepted>
{
    private static readonly TimeSpan TimeForTheAnswer = TimeSpan.FromMilliseconds(500);

    public Task<StopAccepted> HandleAsync(StopReplica request, CancellationToken ct)
    {
        LogStopping(logger, request.RequestedBy);
        _ = StopAfterTheAnswerAsync();
        return Task.FromResult(new StopAccepted());
    }

    private async Task StopAfterTheAnswerAsync()
    {
        await Task.Delay(TimeForTheAnswer, time).ConfigureAwait(false);
        lifetime.StopApplication();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "This replica stops now: {RequestedBy} asked for its restart.")]
    private static partial void LogStopping(ILogger logger, string requestedBy);
}
