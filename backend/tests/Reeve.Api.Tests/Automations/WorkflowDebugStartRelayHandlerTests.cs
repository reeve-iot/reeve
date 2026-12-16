using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Automations;
using Reeve.Api.ExceptionHandling;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Debug;
using Xunit;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowDebugStartRelayHandlerTests : IAsyncLifetime
{
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid sessionId = Guid.NewGuid();
    private readonly Guid workflowId = Guid.NewGuid();
    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly IWorkflowDebugSessionService sessions = Substitute.For<IWorkflowDebugSessionService>();
    private readonly IWorkflowDebugStarts starts = Substitute.For<IWorkflowDebugStarts>();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly IPersonalAccessTokenService tokens = Substitute.For<IPersonalAccessTokenService>();
    private readonly HttpContextAccessor accessor = new();
    private readonly Dictionary<string, Func<string, CancellationToken, Task<string>>> handlers = [];
    private WorkflowDebugStartRelayHandler hosted = null!;

    public async ValueTask InitializeAsync()
    {
        relay.Handle(Arg.Any<string>(), Arg.Any<Func<string, CancellationToken, Task<string>>>())
            .Returns(call =>
            {
                handlers[call.ArgAt<string>(0)] = call.ArgAt<Func<string, CancellationToken, Task<string>>>(1);
                return Substitute.For<IDisposable>();
            });
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(sessions)
            .AddSingleton(starts)
            .AddSingleton(authorization)
            .AddSingleton(tokens)
            .AddSingleton<IExceptionHandler, DomainExceptionHandler>()
            .BuildServiceProvider();
        hosted = new WorkflowDebugStartRelayHandler(
            relay, services.GetRequiredService<IServiceScopeFactory>(), accessor, new ReplicaEligibility(), new HostingPoolA(),
            Options.Create(new JsonOptions()), NullLogger<WorkflowDebugStartRelayHandler>.Instance);
        await hosted.StartAsync(CancellationToken.None);
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns([PermissionCodes.AutomationsManage]);
        SessionOwnedBy(userId);
    }

    public ValueTask DisposeAsync()
    {
        hosted.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_start_the_host_admits_runs_here_with_the_callers_inputs_and_answers_202_with_the_session()
    {
        Decide(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Admitted));

        var reply = await SendAsync(inputsJson: """{"room":"hall"}""");

        reply.Status.Should().Be(DebugStartReply.Answered);
        reply.HttpStatus.Should().Be(StatusCodes.Status202Accepted);
        reply.ContentType.Should().Be("application/json");
        JsonDocument.Parse(reply.Body!).RootElement.GetProperty("id").GetGuid().Should().Be(sessionId);
        await starts.Received(1).StartAsync(
            sessionId, workflowId,
            Arg.Is<IReadOnlyDictionary<string, object?>?>(inputs => ((JsonElement)inputs!["room"]!).GetString() == "hall"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_start_the_run_mode_refuses_answers_409_naming_the_outcome()
    {
        Decide(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Outcome = "skipped", Reason = "single_mode_already_running",
        });

        var reply = await SendAsync();

        reply.HttpStatus.Should().Be(StatusCodes.Status409Conflict);
        reply.ContentType.Should().Be("application/problem+json");
        reply.Body.Should().Contain("single_mode_already_running");
    }

    [Fact]
    public async Task A_start_refused_with_an_exception_answers_as_the_http_pipeline_would_with_its_retry_after()
    {
        Decide(new WorkflowAdmissionDecision(workflowId, WorkflowAdmissionDecisionKind.Refused)
        {
            Exception = new WorkflowCompilationUnansweredException(workflowId, Guid.NewGuid(), new TimeoutException()),
        });

        var reply = await SendAsync();

        reply.Status.Should().Be(DebugStartReply.Answered);
        reply.HttpStatus.Should().Be(StatusCodes.Status503ServiceUnavailable);
        reply.ContentType.Should().StartWith("application/problem+json");
        reply.RetryAfter.Should().Be("5");
    }

    [Fact]
    public async Task A_caller_without_the_automations_permission_is_refused_403_and_nothing_starts()
    {
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns([PermissionCodes.IntegrationsManage]);

        (await SendAsync()).HttpStatus.Should().Be(StatusCodes.Status403Forbidden);
        await NothingStartedAsync();
    }

    [Fact]
    public async Task A_session_of_another_user_is_refused_403_and_nothing_starts()
    {
        SessionOwnedBy(Guid.NewGuid());

        (await SendAsync()).HttpStatus.Should().Be(StatusCodes.Status403Forbidden);
        await NothingStartedAsync();
    }

    [Fact]
    public async Task A_session_that_no_longer_exists_answers_404()
    {
        sessions.GetAsync(sessionId, Arg.Any<CancellationToken>()).Returns((WorkflowDebugSessionResponse?)null);

        (await SendAsync()).HttpStatus.Should().Be(StatusCodes.Status404NotFound);
        await NothingStartedAsync();
    }

    [Fact]
    public async Task Inputs_that_are_not_a_json_object_answer_400()
    {
        (await SendAsync(inputsJson: "[1, 2]")).HttpStatus.Should().Be(StatusCodes.Status400BadRequest);
        await NothingStartedAsync();
    }

    [Fact]
    public async Task A_personal_access_token_that_no_longer_names_the_caller_answers_401()
    {
        var tokenId = Guid.NewGuid();
        tokens.ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Failure(PatRejectionReason.Revoked, tokenId));

        (await SendAsync(patTokenId: tokenId)).HttpStatus.Should().Be(StatusCodes.Status401Unauthorized);
        await NothingStartedAsync();
    }

    [Fact]
    public async Task A_start_under_a_token_without_the_automations_scope_is_refused_even_when_the_owners_role_grants_it()
    {
        var tokenId = Guid.NewGuid();
        tokens.ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(AuthenticationConstants.PermissionsClaim, PermissionCodes.IntegrationsManage),
            ], PatAuthenticationDefaults.SchemeName))));
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(_ => PermissionsOfTheAmbientCaller());

        (await SendAsync(patTokenId: tokenId)).HttpStatus.Should().Be(StatusCodes.Status403Forbidden);
        await NothingStartedAsync();
        accessor.HttpContext.Should().BeNull("the caller is not left behind for the next request");
    }

    private IReadOnlyCollection<string> PermissionsOfTheAmbientCaller() =>
        accessor.HttpContext?.User is { Identity.AuthenticationType: PatAuthenticationDefaults.SchemeName } token
            ? [.. token.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value)]
            : [PermissionCodes.AutomationsManage];

    private void SessionOwnedBy(Guid owner) =>
        sessions.GetAsync(sessionId, Arg.Any<CancellationToken>()).Returns(new WorkflowDebugSessionResponse(
            sessionId, workflowId, null, owner, "[]", null, "Idle", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    private void Decide(WorkflowAdmissionDecision decision) =>
        starts.StartAsync(sessionId, workflowId, Arg.Any<IReadOnlyDictionary<string, object?>?>(), Arg.Any<CancellationToken>()).Returns(decision);

    private Task NothingStartedAsync() => starts.DidNotReceiveWithAnyArgs().StartAsync(default, default, default, default);

    private async Task<DebugStartReply> SendAsync(string? inputsJson = null, Guid? patTokenId = null)
    {
        var payload = JsonSerializer.Serialize(new DebugStartEnvelope(["pool-a"], userId, patTokenId, sessionId, inputsJson), DebugStartJson.Default.DebugStartEnvelope);
        return JsonSerializer.Deserialize(await handlers[WorkflowDebugStartRouter.Kind](payload, CancellationToken.None), DebugStartJson.Default.DebugStartReply)!;
    }

    private sealed class HostingPoolA : IWorkflowRunPlacement
    {
        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(WorkflowRunPlacement.Here);

        public bool HostsAll(IReadOnlyList<string> pools) => pools.SequenceEqual(["pool-a"]);
    }
}
