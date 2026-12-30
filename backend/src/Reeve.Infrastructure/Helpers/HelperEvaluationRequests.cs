using Microsoft.Extensions.Logging;
using Reeve.Application.Helpers;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperEvaluationRequests(IBackendCluster cluster, ILogger<HelperEvaluationRequests> logger) : IHelperEvaluationRequests
{
    public async Task<bool> RequestAsync(Guid helperId, DateTimeOffset? lateReportAtUtc = null)
    {
        try
        {
            await cluster.Grains.GetGrain<IHelperGrain>(helperId).InputsChangedAsync(lateReportAtUtc).ConfigureAwait(false);
            return true;
        }
        catch (WorkflowHostStartingException)
        {
            return false;
        }
        catch (Exception exception)
        {
            LogRequestLost(logger, exception, helperId);
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Helper {HelperId} could not be asked to evaluate. It is evaluated at the next change of what it reads, or when the set of replicas changes.")]
    private static partial void LogRequestLost(ILogger logger, Exception exception, Guid helperId);
}
