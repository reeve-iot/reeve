using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginHost.Protocol;

namespace Reeve.Api.Flows;

public sealed record FlowSubmitEnvelope<TRequest>(Guid UserId, string FlowId, TRequest Request, Guid? PatTokenId = null);

public sealed record FlowSubmitReply(int Status, string Body, string ContentType);

public sealed partial class FlowSubmitRouter(
    IReplicaRequestRelay relay,
    IOwnerRouter owners,
    ReplicaEligibility eligibility,
    IOptions<JsonOptions> mvcJsonOptions,
    ILogger<FlowSubmitRouter> logger)
{
    public const string ConfigFlowSubmit = "configflow.submit";
    public const string RepairFlowSubmit = "repairflow.submit";
    public const string ConfigFlowStart = "configflow.start";
    public const string RepairFlowStart = "repairflow.start";

    internal static readonly TimeSpan ForwardingSlack = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan TakeBudget = TimeSpan.FromSeconds(5);

    internal static readonly TimeSpan PooledStartWait = PoolDeadlines.Call;

    internal static TimeSpan TypeStartWait(TimeSpan typeCatchUp) => typeCatchUp + PooledStartWait;

    internal const int RetryAfterSeconds = 1;

    internal const string NoHostText =
        "No replica can take this request for the plugin's pool now. Check the pool in the cluster status and try again (not_pool_host).";

    internal const string SupervisedInstanceCode = "flow_unavailable_for_supervised_instance";

    internal const string SupervisedInstanceText =
        "Flows of this plugin instance are not available in this build: the instance runs under its pool's supervisor, and its action, repair and configuration flows need scopes in the pool that this build does not open yet. Nothing was started.";

    internal const string StartNoAnswerText =
        "The server running this plugin did not finish starting the flow in time. The flow may have been started and holds one of your active flow slots until it expires; check before trying again.";

    internal const string RepairStartNoAnswerText =
        "The server running this plugin did not finish starting the repair flow in time. The flow may have been started and ends by itself 15 minutes after its last use; check before trying again.";

    private const string SubmitNoAnswerText =
        "The server running this flow did not finish the step in time. It may still complete; check before trying again.";

    private const string SubmitFailedText = "The server running this flow could not complete the step. Please try again.";

    private const string StartFailedText = "The server running this plugin could not start the flow. Please try again.";

    internal const string StartTooLargeText =
        "This start does not fit in the request another replica can relay to the server running this plugin. Nothing was started; shorten what the start carries.";

    private static readonly JsonSerializerOptions EnvelopeOptions = new(JsonSerializerDefaults.Web);

    public bool IsFenced => !eligibility.IsEligible;

    public async Task<IActionResult> SubmitAsync<TRequest>(
        string kind,
        FlowPlacement placement,
        FlowSubmitEnvelope<TRequest> envelope,
        Func<ReplicaProcess?, CancellationToken, Task<bool>> adopt,
        Func<CancellationToken, Task<ObjectResult>> runHere,
        CancellationToken cancellationToken)
    {
        var owner = placement.Owner;
        if (owner == relay.Local)
        {
            if (relay.IsStopping)
                return StoppingHere(envelope.FlowId);
            return IsFenced ? FencedHere(envelope.FlowId) : await runHere(cancellationToken);
        }

        if (owner is not null)
        {
            var outcome = await relay.SendAsync(
                owner,
                kind,
                JsonSerializer.Serialize(envelope, EnvelopeOptions),
                placement.SubmitTimeout + ForwardingSlack,
                TakeBudget,
                cancellationToken);
            if (Forwarded(outcome, owner, LogValue.Safe(envelope.FlowId), "submit", SubmitNoAnswerText, SubmitFailedText) is { } forwarded)
                return forwarded;
        }

        if (relay.IsStopping)
            return StoppingHere(envelope.FlowId);
        if (IsFenced)
            return FencedHere(envelope.FlowId);
        if (!await adopt(owner, cancellationToken))
            return OwnerBusy();
        if (relay.IsStopping)
            return StoppingHere(envelope.FlowId);
        return IsFenced ? FencedHere(envelope.FlowId) : await runHere(cancellationToken);
    }

    public async Task<ActionResult> StartAsync<TStart>(
        string kind,
        FlowStartPlacement placement,
        FlowStartEnvelope<TStart> envelope,
        JsonTypeInfo<FlowStartEnvelope<TStart>> typeInfo,
        TimeSpan wait,
        string noAnswerText,
        Func<CancellationToken, Task<ObjectResult>> runHere,
        CancellationToken cancellationToken)
    {
        switch (placement)
        {
            case FlowStartPlacement.PoolHost host:
                var answer = await owners.AskOwnerAsync(
                    PoolHostKey.Of(host.PoolId),
                    kind,
                    JsonSerializer.Serialize(envelope, typeInfo),
                    new OwnerBudget(wait + ForwardingSlack, TakeBudget, PoolHostKey.OwnerWait),
                    cancellationToken);
                return Started(answer, host.PoolId, kind, noAnswerText);
            case FlowStartPlacement.SupervisedInstance:
                return ErrorResult(StatusCodes.Status400BadRequest, SupervisedInstanceCode, SupervisedInstanceText);
            case FlowStartPlacement.Here:
                return await runHere(cancellationToken);
            default:
                throw new InvalidOperationException($"The flow start placement {placement.GetType().Name} is not a known case.");
        }
    }

    public static FlowStartEnvelope<TStart> ReadStartEnvelope<TStart>(string payload, JsonTypeInfo<FlowStartEnvelope<TStart>> typeInfo) =>
        JsonSerializer.Deserialize(payload, typeInfo) ?? throw new JsonException("Empty flow start envelope.");

    private static ObjectResult NotPoolHost() =>
        ErrorResult(StatusCodes.Status503ServiceUnavailable, Reeve.Application.Plugins.PluginInstanceNotPoolHostException.ErrorCode, NoHostText);

    private ActionResult Started(OwnerAnswer answer, string poolId, string kind, string noAnswerText)
    {
        switch (answer)
        {
            case OwnerAnswer.Ran ran:
                return ToResult(ran.Reply);
            case OwnerAnswer.NotRun { Reason: OwnerNotRunReason.NoOwner }:
                return NotPoolHost();
            case OwnerAnswer.NotRun { Reason: OwnerNotRunReason.TooLarge }:
                return ErrorResult(StatusCodes.Status413PayloadTooLarge, errorCode: null, StartTooLargeText);
            case OwnerAnswer.NotRun { Reason: OwnerNotRunReason.NotTaken }:
                LogStartNotTaken(logger, LogValue.Safe(poolId), kind);
                return OwnerBusy();
            case OwnerAnswer.Unconfirmed { Reason: OwnerUnconfirmedReason.NoAnswer }:
                LogStartNoAnswer(logger, LogValue.Safe(poolId), kind);
                return ErrorResult(StatusCodes.Status504GatewayTimeout, ConfigFlowErrorCodes.FlowOwnerNoAnswer, noAnswerText);
            default:
                return ErrorResult(StatusCodes.Status500InternalServerError, errorCode: null, StartFailedText);
        }
    }

    private ActionResult? Forwarded(
        ReplicaRelayOutcome outcome, ReplicaProcess owner, string? flowId, string call, string noAnswerText, string failedText)
    {
        switch (outcome)
        {
            case ReplicaRelayOutcome.Answered answered:
                return ToResult(answered.Reply);
            case ReplicaRelayOutcome.NotTaken:
                logger.LogWarning("Flow {FlowId}: its owner {ReplicaId} did not take a forwarded {Call}: it was busy, or not reached in time.",
                    flowId, owner.ReplicaId, call);
                return OwnerBusy();
            case ReplicaRelayOutcome.NoAnswer:
                logger.LogWarning("Flow {FlowId}: its owner {ReplicaId} took a forwarded {Call} and did not answer in time.",
                    flowId, owner.ReplicaId, call);
                return ErrorResult(StatusCodes.Status504GatewayTimeout, ConfigFlowErrorCodes.FlowOwnerNoAnswer, noAnswerText);
            case ReplicaRelayOutcome.Failed:
                return ErrorResult(StatusCodes.Status500InternalServerError, errorCode: null, failedText);
            default:
                return null;
        }
    }

    public string ToReply(ObjectResult result)
    {
        var body = result.Value is null
            ? string.Empty
            : JsonSerializer.Serialize(result.Value, result.Value.GetType(), mvcJsonOptions.Value.JsonSerializerOptions);
        var contentType = result.Value is ProblemDetails ? "application/problem+json" : "application/json";
        return JsonSerializer.Serialize(
            new FlowSubmitReply(result.StatusCode ?? StatusCodes.Status200OK, body, contentType), EnvelopeOptions);
    }

    public static Guid? PatTokenIdOf(System.Security.Claims.ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst(PatScopeClaims.TokenIdClaim)?.Value, out var tokenId) ? tokenId : null;

    public static FlowSubmitEnvelope<TRequest> ReadEnvelope<TRequest>(string payload) =>
        JsonSerializer.Deserialize<FlowSubmitEnvelope<TRequest>>(payload, EnvelopeOptions)
        ?? throw new JsonException("Empty flow submit envelope.");

    private static ContentResult ToResult(string reply)
    {
        var parsed = JsonSerializer.Deserialize<FlowSubmitReply>(reply, EnvelopeOptions)
            ?? throw new JsonException("Empty flow submit reply.");
        return new ContentResult { StatusCode = parsed.Status, Content = parsed.Body, ContentType = parsed.ContentType };
    }

    private RetryLaterResult StoppingHere(string flowId)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var safeFlowId = LogValue.Safe(flowId);
            LogProcessStopping(logger, safeFlowId);
        }

        return OwnerBusy();
    }

    private RetryLaterResult FencedHere(string flowId)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            var safeFlowId = LogValue.Safe(flowId);
            LogReplicaFenced(logger, safeFlowId);
        }

        return OwnerBusy();
    }

    private static RetryLaterResult OwnerBusy() => new(OwnerBusyProblem());

    internal static ObjectResult OwnerBusyProblem() =>
        ErrorResult(StatusCodes.Status503ServiceUnavailable, ConfigFlowErrorCodes.FlowOwnerBusy,
            "The server running this flow is busy. Please try again.");

    private static ObjectResult ErrorResult(int status, string? errorCode, string detail)
    {
        var problem = new ProblemDetails { Status = status, Detail = detail };
        if (errorCode is not null)
            problem.Extensions[ConfigFlowErrorCodes.ErrorCodeExtensionKey] = errorCode;
        return new ObjectResult(problem) { StatusCode = status };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Flow {FlowId}: not submitted, because this process is stopping.")]
    private static partial void LogProcessStopping(ILogger logger, string? flowId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Flow {FlowId}: not submitted, because this replica is fenced.")]
    private static partial void LogReplicaFenced(ILogger logger, string? flowId);

    private sealed class RetryLaterResult(ObjectResult inner) : ActionResult
    {
        public override Task ExecuteResultAsync(ActionContext context)
        {
            context.HttpContext.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return inner.ExecuteResultAsync(context);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The host of pool {PoolId} did not take a forwarded start of kind {Kind}: it was busy, or not reached in time.")]
    private static partial void LogStartNotTaken(ILogger logger, string? poolId, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The host of pool {PoolId} took a forwarded start of kind {Kind} and did not answer in time.")]
    private static partial void LogStartNoAnswer(ILogger logger, string? poolId, string kind);
}
