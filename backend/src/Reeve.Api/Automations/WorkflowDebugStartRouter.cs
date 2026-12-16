using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Infrastructure.Automations.Placement;

namespace Reeve.Api.Automations;

public sealed record DebugStartEnvelope(
    [property: JsonRequired] IReadOnlyList<string> Pools,
    [property: JsonRequired] Guid UserId,
    Guid? PatTokenId,
    [property: JsonRequired] Guid SessionId,
    string? InputParametersJson)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Pools = [").AppendJoin(", ", Pools).Append(']')
            .Append(", UserId = ").Append(UserId)
            .Append(", SessionId = ").Append(SessionId)
            .Append(", InputParametersJson = ").Append(InputParametersJson is null ? "null" : "***");
        return true;
    }
}

public sealed record DebugStartReply(
    [property: JsonRequired] string Status,
    string? Declined,
    int? HttpStatus,
    string? Body,
    string? ContentType,
    string? RetryAfter)
{
    public const string Answered = "answered";

    public const string Declining = "declined";

    public static DebugStartReply DeclinedBecause(string reason) => new(Declining, reason, null, null, null, null);

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Status = ").Append(Status)
            .Append(", Declined = ").Append(Declined)
            .Append(", HttpStatus = ").Append(HttpStatus);
        return true;
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(DebugStartEnvelope))]
[JsonSerializable(typeof(DebugStartReply))]
internal sealed partial class DebugStartJson : JsonSerializerContext;

public sealed partial class WorkflowDebugStartRouter(
    IWorkflowRunPlacement placement,
    IOwnerRouter owners,
    ILogger<WorkflowDebugStartRouter> logger)
{
    public const string Kind = "workflow.debug-start";

    internal static readonly TimeSpan AnswerBudget = TimeSpan.FromSeconds(30);

    internal static readonly TimeSpan TakeBudget = TimeSpan.FromSeconds(5);

    internal const string MayHaveStartedText =
        "The server hosting the pool of this workflow's blocks took the debug run and did not answer in time. The run may have started; check the session before starting it again.";

    public async Task<ActionResult?> StartAtPoolHostAsync(
        Guid workflowId, Guid userId, Guid? patTokenId, Guid sessionId, string? inputParametersJson, CancellationToken cancellationToken)
    {
        if (await placement.ForWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false) is not WorkflowRunPlacement.PoolHost host)
            return null;

        var answer = await owners.AskOwnerAsync(
            host.Key,
            Kind,
            JsonSerializer.Serialize(new DebugStartEnvelope(host.Pools, userId, patTokenId, sessionId, inputParametersJson), DebugStartJson.Default.DebugStartEnvelope),
            new OwnerBudget(AnswerBudget, TakeBudget, PoolHostKey.OwnerWait),
            cancellationToken).ConfigureAwait(false);
        switch (answer)
        {
            case OwnerAnswer.Ran ran when Read(ran.Reply) is { } replied:
                if (replied is { Status: DebugStartReply.Answered, HttpStatus: { } status })
                    return new RelayedResult(status, replied.Body ?? string.Empty, replied.ContentType, replied.RetryAfter);
                if (logger.IsEnabled(LogLevel.Information))
                    LogDeclined(logger, sessionId, LogValue.Safe(host.Pools[0]), replied.Declined);
                return null;
            case OwnerAnswer.NotRun notRun:
                if (logger.IsEnabled(LogLevel.Information))
                    LogNotRun(logger, sessionId, LogValue.Safe(host.Pools[0]), notRun.Reason);
                return null;
            default:
                LogMayHaveStarted(logger, sessionId, LogValue.Safe(host.Pools[0]));
                return new ObjectResult(new ProblemDetails { Status = StatusCodes.Status504GatewayTimeout, Detail = MayHaveStartedText })
                {
                    StatusCode = StatusCodes.Status504GatewayTimeout,
                };
        }
    }

    private static DebugStartReply? Read(string reply)
    {
        try
        {
            return JsonSerializer.Deserialize(reply, DebugStartJson.Default.DebugStartReply);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class RelayedResult(int status, string body, string? contentType, string? retryAfter) : ActionResult
    {
        public override Task ExecuteResultAsync(ActionContext context)
        {
            if (retryAfter is not null)
                context.HttpContext.Response.Headers.RetryAfter = retryAfter;
            return new ContentResult { StatusCode = status, Content = body, ContentType = contentType }.ExecuteResultAsync(context);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Debug session {SessionId} runs at this replica: the host of pool {PoolId} declined it ({Reason}).")]
    private static partial void LogDeclined(ILogger logger, Guid sessionId, string? poolId, string? reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Debug session {SessionId} runs at this replica: the host of pool {PoolId} did not take it ({Reason}).")]
    private static partial void LogNotRun(ILogger logger, Guid sessionId, string? poolId, OwnerNotRunReason reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Debug session {SessionId} was handed to the host of pool {PoolId}, which did not confirm it; the run may have started there.")]
    private static partial void LogMayHaveStarted(ILogger logger, Guid sessionId, string? poolId);
}
