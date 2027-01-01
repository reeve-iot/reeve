using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Machine.Kernel;

namespace Reeve.Infrastructure.Workflows.Waking;

internal sealed partial class HelperValueWaits(ILiveHelperValues values, ILogger<HelperValueWaits> logger)
    : IWorkflowRunWaitSource
{
    public WorkflowRunWaitClaim? Claim(IEnumerable<string> keys)
    {
        var claimed = new List<(string Key, Guid HelperId)>();
        foreach (var key in keys)
        {
            if (HelperWaitKey.TryParse(key, out var helperId))
            {
                claimed.Add((key, helperId));
            }
        }

        return claimed.Count == 0
            ? null
            : new WorkflowRunWaitClaim(
                [.. claimed.Select(wait => wait.Key)],
                async (executionId, waitSequence, _) =>
                {
                    await Task.WhenAll(claimed.Select(wait => AttachOneAsync(executionId, wait.HelperId, waitSequence)))
                        .ConfigureAwait(false);
                    return new MachineRunDelivery(claimed[0].Key, waitSequence);
                });
    }

    public void Detach(Guid executionId, string key, long waitSequence)
    {
        if (!HelperWaitKey.TryParse(key, out var helperId))
        {
            return;
        }

        using var flow = ExecutionContext.SuppressFlow();
        _ = DetachInBackgroundAsync(helperId, executionId, waitSequence);
    }

    private async Task AttachOneAsync(Guid executionId, Guid helperId, long waitSequence)
    {
        try
        {
            await values.AttachAsync(helperId, executionId, waitSequence).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogAttachFailed(logger, exception, executionId, helperId);
        }
    }

    private async Task DetachInBackgroundAsync(Guid helperId, Guid executionId, long waitSequence)
    {
        try
        {
            await values.DetachAsync(helperId, executionId, waitSequence).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            LogDetachFailed(logger, exception, executionId, waitSequence, helperId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The workflow run {ExecutionId} could not attach its wait to helper {HelperId}; it may miss changes and then ends at its timeout.")]
    private static partial void LogAttachFailed(ILogger logger, Exception exception, Guid executionId, Guid helperId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The wait {WaitSequence} of the workflow run {ExecutionId} could not be detached from helper {HelperId}; the entry stays until the helper's grain ends.")]
    private static partial void LogDetachFailed(ILogger logger, Exception exception, Guid executionId, long waitSequence, Guid helperId);
}
