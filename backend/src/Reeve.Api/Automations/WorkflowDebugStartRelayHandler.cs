using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Reeve.Api.Controllers;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using ReeveWorkflow.Debug;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Automations;

public sealed partial class WorkflowDebugStartRelayHandler(
    IReplicaRequestRelay relay,
    IServiceScopeFactory scopeFactory,
    IHttpContextAccessor httpContextAccessor,
    ReplicaEligibility eligibility,
    IWorkflowRunPlacement placement,
    IOptions<JsonOptions> mvcJsonOptions,
    ILogger<WorkflowDebugStartRelayHandler> logger) : IHostedService, IDisposable
{
    private IDisposable? registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registration = relay.Handle(WorkflowDebugStartRouter.Kind, HandleAsync);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        registration?.Dispose();
        registration = null;
    }

    internal async Task<string> HandleAsync(string payload, CancellationToken cancellationToken)
    {
        DebugStartEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize(payload, DebugStartJson.Default.DebugStartEnvelope);
        }
        catch (JsonException ex)
        {
            LogUnreadable(logger, ex);
            envelope = null;
        }

        if (envelope is null)
            return Write(DebugStartReply.DeclinedBecause(ForwardedStartDeclines.Unreadable));
        if (!eligibility.IsEligible)
            return Write(DebugStartReply.DeclinedBecause(ForwardedStartDeclines.Fenced));
        if (!placement.HostsAll(envelope.Pools))
            return Write(DebugStartReply.DeclinedBecause(ForwardedStartDeclines.NotHost));

        await using var scope = scopeFactory.CreateAsyncScope();
        var httpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        httpContext.Request.Path = $"/api/workflows/debug-sessions/{envelope.SessionId}/execute";
        try
        {
            return Write(Reply(await StartHereAsync(scope.ServiceProvider, httpContext, envelope, cancellationToken)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Write(await RenderAsync(scope.ServiceProvider, httpContext, ex, cancellationToken));
        }
        finally
        {
            httpContextAccessor.HttpContext = null;
        }
    }

    private async Task<ActionResult> StartHereAsync(
        IServiceProvider services, HttpContext httpContext, DebugStartEnvelope envelope, CancellationToken cancellationToken)
    {
        var caller = await FlowSubmitRelayHandlers.CallerAsync(services, envelope.UserId, envelope.PatTokenId, cancellationToken);
        if (caller is null)
            return Problem(StatusCodes.Status401Unauthorized, "The personal access token of this request is no longer valid.");
        httpContext.User = caller;
        httpContextAccessor.HttpContext = httpContext;

        var permissions = await services.GetRequiredService<IAuthorizationService>().GetPermissionCodesAsync(envelope.UserId, cancellationToken);
        if (!permissions.Contains(PermissionCodes.AutomationsManage, StringComparer.Ordinal))
            return Problem(StatusCodes.Status403Forbidden, "A forwarded debug run was started by a caller without the automations permission.");

        var sessions = services.GetRequiredService<IWorkflowDebugSessionService>();
        var session = await sessions.GetAsync(envelope.SessionId, cancellationToken);
        if (session is null)
            return Problem(StatusCodes.Status404NotFound, WorkflowDebugController.DebugSessionNotFoundMessage);
        if (session.OwnerUserId != envelope.UserId)
            return Problem(StatusCodes.Status403Forbidden, "The debug session belongs to another user.");
        if (!WorkflowDebugController.TryReadInputs(envelope.InputParametersJson, out var inputs))
            return Problem(StatusCodes.Status400BadRequest, WorkflowDebugController.InputsNotAnObjectText);

        return await WorkflowDebugController.ExecuteHereAsync(
            sessions, services.GetRequiredService<IWorkflowDebugStarts>(), session, inputs, cancellationToken);
    }

    private DebugStartReply Reply(ActionResult result)
    {
        if (result is not ObjectResult objectResult)
            throw new InvalidOperationException($"A debug start answered {result.GetType().Name}, which a forward cannot carry.");

        var body = objectResult.Value is null
            ? string.Empty
            : JsonSerializer.Serialize(objectResult.Value, objectResult.Value.GetType(), mvcJsonOptions.Value.JsonSerializerOptions);
        var contentType = objectResult.Value is ProblemDetails ? "application/problem+json" : "application/json";
        return new DebugStartReply(
            DebugStartReply.Answered, null, objectResult.StatusCode ?? StatusCodes.Status200OK, body, contentType, null);
    }

    private static async Task<DebugStartReply> RenderAsync(
        IServiceProvider services, HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        httpContext.Response.Body = body;
        foreach (var handler in services.GetServices<IExceptionHandler>())
        {
            if (await handler.TryHandleAsync(httpContext, exception, cancellationToken))
            {
                var retryAfter = httpContext.Response.Headers.RetryAfter;
                return new DebugStartReply(
                    DebugStartReply.Answered,
                    null,
                    httpContext.Response.StatusCode,
                    Encoding.UTF8.GetString(body.ToArray()),
                    httpContext.Response.ContentType,
                    retryAfter.Count == 0 ? null : retryAfter.ToString());
            }
        }

        throw new InvalidOperationException("No exception handler answered the failure of a forwarded debug start.", exception);
    }

    private static ObjectResult Problem(int status, string detail) =>
        new(new ProblemDetails { Status = status, Detail = detail }) { StatusCode = status };

    private static string Write(DebugStartReply reply) => JsonSerializer.Serialize(reply, DebugStartJson.Default.DebugStartReply);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A forwarded debug run start could not be read on this replica; it was not started.")]
    private static partial void LogUnreadable(ILogger logger, Exception exception);
}
