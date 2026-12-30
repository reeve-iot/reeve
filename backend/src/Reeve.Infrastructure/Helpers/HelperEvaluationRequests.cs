using Microsoft.Extensions.Logging;
using Reeve.Application.Helpers;
using Reeve.Application.Workflows;
using Reeve.Infrastructure.BackendCluster;

namespace Reeve.Infrastructure.Helpers;

internal sealed partial class HelperEvaluationRequests(IBackendCluster cluster, ILogger<HelperEvaluationRequests> logger) : IHelperEvaluationRequests
{
    public Task<bool> RequestAsync(Guid helperId, ChangedHelperInput? input = null) =>
        AskAsync(helperId, grain => grain.InputsChangedAsync(input?.DeviceOrHelperId, input?.LateReportAtUtc));

    public Task<bool> RequestAfterSwitchAsync(Guid helperId, Guid logicalDeviceId, DateTimeOffset? lateReportAtUtc = null) =>
        AskAsync(helperId, grain => grain.SourceSwitchedAsync(logicalDeviceId, lateReportAtUtc));

    private async Task<bool> AskAsync(Guid helperId, Func<IHelperGrain, Task> ask)
    {
        try
        {
            await ask(cluster.Grains.GetGrain<IHelperGrain>(helperId)).ConfigureAwait(false);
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
