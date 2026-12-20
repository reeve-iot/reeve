using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Application.Abstractions;
using Reeve.Application.Common;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.Flows;

public sealed record FlowSubmitEnvelope<TRequest>(Guid UserId, string FlowId, TRequest Request, Guid? PatTokenId = null);

public sealed record FlowSubmitReply(int Status, string Body, string ContentType);

public sealed partial class FlowSubmitRouter(
    IReplicaRequestRelay relay,
    ReplicaEligibility eligibility,
    IOptions<JsonOptions> mvcJsonOptions,
    ILogger<FlowSubmitRouter> logger)
{
    public const string ConfigFlowSubmit = "configflow.submit";
    public const string RepairFlowSubmit = "repairflow.submit";

    internal static readonly TimeSpan ForwardingSlack = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan TakeBudget = TimeSpan.FromSeconds(5);

    internal const int RetryAfterSeconds = 1;

    private const string SubmitNoAnswerText =
        "The server running this flow did not finish the step in time. It may still complete; check before trying again.";

    private const string SubmitFailedText = "The server running this flow could not complete the step. Please try again.";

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

        if (owner is not null && !placement.Roaming)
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
}
