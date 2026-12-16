using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;

namespace Reeve.Infrastructure.Automations.Placement;

internal enum ForwardedStart
{
    RunHere,
    Started,
    MayHaveStarted,
}

public sealed partial class FireStartForwarding(
    IWorkflowRunPlacement placement,
    IOwnerRouter owners,
    ILogger<FireStartForwarding> logger)
{
    public const string Kind = "workflow.fire-start";

    internal static readonly TimeSpan AnswerBudget = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan TakeBudget = TimeSpan.FromSeconds(5);

    internal async Task<ForwardedStart> StartAtPoolHostAsync(FireRunStart start, CancellationToken cancellationToken)
    {
        if (await placement.ForWorkflowAsync(start.WorkflowId, cancellationToken).ConfigureAwait(false) is not WorkflowRunPlacement.PoolHost host)
            return ForwardedStart.RunHere;

        var answer = await owners.AskOwnerAsync(
            host.Key,
            Kind,
            JsonSerializer.Serialize(ForwardedFireStart.Of(host.Pools, start), FireStartJson.Default.ForwardedFireStart),
            new OwnerBudget(AnswerBudget, TakeBudget, PoolHostKey.OwnerWait),
            cancellationToken).ConfigureAwait(false);
        return Mapped(answer, host, start);
    }

    private ForwardedStart Mapped(OwnerAnswer answer, WorkflowRunPlacement.PoolHost host, FireRunStart start)
    {
        switch (answer)
        {
            case OwnerAnswer.Ran ran when Read(ran.Reply) is { } replied:
                if (replied.Status == ForwardedStartAnswer.Decided)
                    return ForwardedStart.Started;
                if (logger.IsEnabled(LogLevel.Information))
                    LogDeclined(logger, start.TriggerId, start.WorkflowId, LogValue.Safe(host.Pools[0]), replied.Declined);
                return ForwardedStart.RunHere;
            case OwnerAnswer.NotRun notRun:
                if (logger.IsEnabled(LogLevel.Information))
                    LogNotRun(logger, start.TriggerId, start.WorkflowId, LogValue.Safe(host.Pools[0]), notRun.Reason);
                return ForwardedStart.RunHere;
            default:
                LogMayHaveStarted(logger, start.TriggerId, start.WorkflowId, LogValue.Safe(host.Pools[0]));
                return ForwardedStart.MayHaveStarted;
        }
    }

    private static ForwardedStartAnswer? Read(string reply)
    {
        try
        {
            return JsonSerializer.Deserialize(reply, FireStartJson.Default.ForwardedStartAnswer);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The run of trigger {TriggerId} (workflow {WorkflowId}) starts at this replica: the host of pool {PoolId} declined it ({Reason}).")]
    private static partial void LogDeclined(ILogger logger, Guid triggerId, Guid workflowId, string? poolId, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The run of trigger {TriggerId} (workflow {WorkflowId}) starts at this replica: the host of pool {PoolId} did not take it ({Reason}).")]
    private static partial void LogNotRun(ILogger logger, Guid triggerId, Guid workflowId, string? poolId, OwnerNotRunReason reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The run of trigger {TriggerId} (workflow {WorkflowId}) was handed to the host of pool {PoolId}, which did not confirm it; it may have started there, so it is not started here.")]
    private static partial void LogMayHaveStarted(ILogger logger, Guid triggerId, Guid workflowId, string poolId);
}
