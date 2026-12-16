using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Automations;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Automations.Placement;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Api.Tests.Automations;

public sealed class WorkflowDebugStartRouterTests
{
    private static readonly Guid WorkflowId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid SessionId = Guid.NewGuid();

    [Fact]
    public async Task A_debug_run_placed_here_is_not_sent_and_runs_here()
    {
        var owners = new ScriptedOwners(new OwnerAnswer.NotRun(OwnerNotRunReason.NoOwner));

        (await Router(WorkflowRunPlacement.Here, owners).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, null, CancellationToken.None))
            .Should().BeNull();
        owners.Asked.Should().BeEmpty();
    }

    [Fact]
    public async Task The_answer_of_the_pool_host_reaches_the_caller_unchanged_with_its_retry_after()
    {
        var reply = new DebugStartReply(DebugStartReply.Answered, null, StatusCodes.Status409Conflict, "{\"detail\":\"no\"}", "application/problem+json", "5");
        var owners = new ScriptedOwners(new OwnerAnswer.Ran(JsonSerializer.Serialize(reply, DebugStartJson.Default.DebugStartReply)));

        var result = await Router(Host, owners).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, "{\"a\":1}", CancellationToken.None);

        var response = await ExecuteAsync(result!);
        response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        response.ContentType.Should().Be("application/problem+json");
        response.Headers.RetryAfter.ToString().Should().Be("5");
        response.Body.Position = 0;
        (await new StreamReader(response.Body).ReadToEndAsync()).Should().Be("{\"detail\":\"no\"}");
        var (key, kind, payload) = owners.Asked.Should().ContainSingle().Subject;
        key.Should().Be(PoolHostKey.Of("pool-a"));
        kind.Should().Be(WorkflowDebugStartRouter.Kind);
        JsonSerializer.Deserialize(payload, DebugStartJson.Default.DebugStartEnvelope)
            .Should().BeEquivalentTo(new DebugStartEnvelope(["pool-a"], UserId, null, SessionId, "{\"a\":1}"));
    }

    [Theory]
    [InlineData(OwnerNotRunReason.NoOwner)]
    [InlineData(OwnerNotRunReason.NotTaken)]
    [InlineData(OwnerNotRunReason.TooLarge)]
    public async Task A_debug_run_the_host_did_not_take_runs_here(OwnerNotRunReason reason)
    {
        (await Router(Host, new ScriptedOwners(new OwnerAnswer.NotRun(reason))).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, null, CancellationToken.None))
            .Should().BeNull();
    }

    [Fact]
    public async Task A_debug_run_the_host_declined_runs_here()
    {
        var declined = JsonSerializer.Serialize(DebugStartReply.DeclinedBecause(ForwardedStartDeclines.NotHost), DebugStartJson.Default.DebugStartReply);

        (await Router(Host, new ScriptedOwners(new OwnerAnswer.Ran(declined))).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, null, CancellationToken.None))
            .Should().BeNull();
    }

    [Theory]
    [InlineData(OwnerUnconfirmedReason.NoAnswer)]
    [InlineData(OwnerUnconfirmedReason.Fault)]
    public async Task A_debug_run_the_host_took_without_answering_is_a_504_that_says_it_may_have_started(OwnerUnconfirmedReason reason)
    {
        var result = await Router(Host, new ScriptedOwners(new OwnerAnswer.Unconfirmed(reason))).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, null, CancellationToken.None);

        var problem = result.Should().BeOfType<ObjectResult>().Subject;
        problem.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
        problem.Value.Should().BeOfType<ProblemDetails>().Which.Detail.Should().Be(WorkflowDebugStartRouter.MayHaveStartedText);
    }

    [Fact]
    public async Task A_debug_run_the_host_ran_and_answered_unreadably_is_a_504_that_says_it_may_have_started()
    {
        var result = await Router(Host, new ScriptedOwners(new OwnerAnswer.Ran("not json"))).StartAtPoolHostAsync(WorkflowId, UserId, null, SessionId, null, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);
    }

    [Fact]
    public void A_debug_start_printed_in_a_log_or_a_failure_shows_no_inputs_and_no_response_body()
    {
        var envelope = new DebugStartEnvelope(["pool-a"], UserId, null, SessionId, "{\"pin\":\"0000\"}");
        var reply = new DebugStartReply(DebugStartReply.Answered, null, 202, "{\"token\":\"4711\"}", "application/json", null);

        envelope.ToString().Should().Contain(SessionId.ToString()).And.NotContain("0000");
        reply.ToString().Should().Contain("202").And.NotContain("4711");
    }

    [Theory]
    [InlineData("not json", ForwardedStartDeclines.Unreadable)]
    [InlineData("{\"pools\":[\"pool-a\"],\"userId\":\"00000000-0000-0000-0000-000000000001\",\"sessionId\":\"00000000-0000-0000-0000-000000000002\"}", ForwardedStartDeclines.NotHost)]
    public async Task A_host_declines_a_start_it_cannot_read_or_whose_pools_it_does_not_all_publish(string payload, string reason)
    {
        var reply = await Handler(new ReplicaEligibility()).HandleAsync(payload, CancellationToken.None);

        JsonSerializer.Deserialize(reply, DebugStartJson.Default.DebugStartReply).Should().Be(DebugStartReply.DeclinedBecause(reason));
    }

    [Fact]
    public async Task A_fenced_host_declines_a_debug_start()
    {
        var eligibility = new ReplicaEligibility();
        eligibility.Fence();
        var payload = JsonSerializer.Serialize(new DebugStartEnvelope(["pool-a"], UserId, null, SessionId, null), DebugStartJson.Default.DebugStartEnvelope);

        var reply = await Handler(eligibility).HandleAsync(payload, CancellationToken.None);

        JsonSerializer.Deserialize(reply, DebugStartJson.Default.DebugStartReply).Should().Be(DebugStartReply.DeclinedBecause(ForwardedStartDeclines.Fenced));
    }

    private static readonly WorkflowRunPlacement.PoolHost Host = new(["pool-a"]);

    private static WorkflowDebugStartRouter Router(WorkflowRunPlacement placement, IOwnerRouter owners) =>
        new(new FixedPlacement(placement), owners, NullLogger<WorkflowDebugStartRouter>.Instance);

    private static WorkflowDebugStartRelayHandler Handler(ReplicaEligibility eligibility) =>
        new(Substitute.For<IReplicaRequestRelay>(), Substitute.For<IServiceScopeFactory>(), new HttpContextAccessor(), eligibility,
            new FixedPlacement(WorkflowRunPlacement.Here), Options.Create(new JsonOptions()), NullLogger<WorkflowDebugStartRelayHandler>.Instance);

    private static async Task<HttpResponse> ExecuteAsync(ActionResult result)
    {
        var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = services };
        httpContext.Response.Body = new MemoryStream();
        await result.ExecuteResultAsync(new ActionContext(httpContext, new RouteData(), new ActionDescriptor()));
        return httpContext.Response;
    }

    private sealed class FixedPlacement(WorkflowRunPlacement placement) : IWorkflowRunPlacement
    {
        public Task<WorkflowRunPlacement> ForWorkflowAsync(Guid workflowId, CancellationToken cancellationToken) => Task.FromResult(placement);

        public bool HostsAll(IReadOnlyList<string> pools) => false;
    }

    private sealed class ScriptedOwners(OwnerAnswer answer) : IOwnerRouter
    {
        public List<(OwnerKey Key, string Kind, string Payload)> Asked { get; } = [];

        public TimeSpan SendOverhead => TimeSpan.Zero;

        public Task<OwnerAnswer> AskOwnerAsync(OwnerKey key, string kind, string payload, OwnerBudget budget, CancellationToken cancellationToken)
        {
            Asked.Add((key, kind, payload));
            return Task.FromResult(answer);
        }
    }
}
