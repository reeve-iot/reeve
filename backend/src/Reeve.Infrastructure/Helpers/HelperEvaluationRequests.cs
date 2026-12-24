using Microsoft.Extensions.Logging;
using Reeve.Application.Helpers;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperEvaluationRequests(IBackendCluster cluster, ILogger<HelperEvaluationRequests> logger) : IHelperEvaluationRequests
{
    public void Request(Guid helperId) => _ = RequestAsync(helperId);

    private async Task RequestAsync(Guid helperId)
    {
        try
        {
            await cluster.Grains.GetGrain<IHelperEvaluationGrain>(helperId).InputsChangedAsync().ConfigureAwait(false);
        }
        catch (WorkflowHostStartingException)
        {
        }
        catch (Exception exception)
        {
            LogRequestLost(logger, exception, helperId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Helper {HelperId} could not be asked to evaluate. It is evaluated at the next change of what it reads, or when the set of replicas changes.")]
    private static partial void LogRequestLost(ILogger logger, Exception exception, Guid helperId);
}
