using System.Security.Claims;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Contracts;

namespace Reeve.Api.Flows;

public sealed class FlowSubmitRelayHandlers(
    IReplicaRequestRelay relay,
    IServiceScopeFactory scopeFactory,
    IHttpContextAccessor httpContextAccessor,
    FlowSubmitRouter router,
    IConfigFlowEndNotifier endNotifier) : IHostedService, IDisposable
{
    private readonly List<IDisposable> registrations = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        registrations.Add(relay.Handle(FlowSubmitRouter.ConfigFlowSubmit, (payload, ct) =>
            RunAsync<ConfigFlowSubmitRequest>(payload, (services, envelope, token) =>
                PluginConfigFlowController.SubmitHereAsync(
                    services.GetRequiredService<IConfigFlowOrchestrator>(), envelope.UserId, envelope.FlowId, envelope.Request, token), ct)));
        registrations.Add(relay.Handle(FlowSubmitRouter.RepairFlowSubmit, (payload, ct) =>
            RunAsync<RepairFlowSubmitRequest>(payload, (services, envelope, token) =>
                AlertRepairFlowsController.SubmitRepairFlowHereAsync(
                    services.GetRequiredService<IRepairFlowOrchestrator>(), envelope.UserId, envelope.FlowId, envelope.Request, token), ct)));
        registrations.Add(relay.Handle(ConfigFlowEndRelay.Kind, async (payload, ct) =>
        {
            if (router.IsFenced)
                return ConfigFlowEndRelay.Busy;

            var (target, reason) = ConfigFlowEndRelay.Read(payload);
            await endNotifier.RunHereAsync(target, reason, ct);
            return ConfigFlowEndRelay.Done;
        }));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        foreach (var registration in registrations)
            registration.Dispose();
        registrations.Clear();
    }

    internal static async Task<ClaimsPrincipal?> CallerAsync(
        IServiceProvider services, Guid userId, Guid? patTokenId, CancellationToken cancellationToken)
    {
        if (patTokenId is not { } tokenId)
            return new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], authenticationType: "ReplicaRelay"));

        var resolved = await services.GetRequiredService<IPersonalAccessTokenService>()
            .ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, cancellationToken);
        return resolved is { Succeeded: true, Principal: { } principal }
            && principal.FindFirst(ClaimTypes.NameIdentifier)?.Value == userId.ToString()
                ? principal
                : null;
    }

    private static Microsoft.AspNetCore.Mvc.ObjectResult TokenNoLongerValid() =>
        new(new Microsoft.AspNetCore.Mvc.ProblemDetails
        {
            Status = StatusCodes.Status401Unauthorized,
            Detail = "The personal access token of this request is no longer valid.",
        })
        { StatusCode = StatusCodes.Status401Unauthorized };

    private async Task<string> RunAsync<TRequest>(
        string payload,
        Func<IServiceProvider, FlowSubmitEnvelope<TRequest>, CancellationToken, Task<Microsoft.AspNetCore.Mvc.ObjectResult>> submit,
        CancellationToken cancellationToken)
    {
        if (router.IsFenced)
            return router.ToReply(FlowSubmitRouter.OwnerBusyProblem());

        var envelope = FlowSubmitRouter.ReadEnvelope<TRequest>(payload);
        await using var scope = scopeFactory.CreateAsyncScope();

        var caller = await CallerAsync(scope.ServiceProvider, envelope.UserId, envelope.PatTokenId, cancellationToken);
        if (caller is null)
            return router.ToReply(TokenNoLongerValid());
        httpContextAccessor.HttpContext = new DefaultHttpContext
        {
            User = caller,
            RequestServices = scope.ServiceProvider,
        };

        try
        {
            var result = await submit(scope.ServiceProvider, envelope, cancellationToken);
            return router.ToReply(result);
        }
        finally
        {
            httpContextAccessor.HttpContext = null;
        }
    }
}
