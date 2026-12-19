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
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Xunit;

namespace Reeve.Api.Tests.Flows;

public sealed class FlowSubmitRouterTests
{
    private static readonly ReplicaProcess Here = new("here", Guid.NewGuid());
    private static readonly ReplicaProcess Peer = new("peer", Guid.NewGuid());
    private static readonly TimeSpan SubmitTimeout = TimeSpan.FromSeconds(30);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly List<ReplicaProcess?> adoptedFrom = [];
    private bool adoptionWins = true;
    private Action duringAdoption = () => { };
    private int ranHere;
    private readonly ReplicaEligibility eligibility = new();

    public FlowSubmitRouterTests() => relay.Local.Returns(Here);

    [Fact]
    public async Task A_flow_owned_here_runs_here_without_the_relay()
    {
        var result = await RouteAsync(owner: Here);

        ranHere.Should().Be(1);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);
        (await ExecuteAsync(result)).Status.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task A_stopping_process_runs_no_submit_of_its_own_flow_and_asks_the_caller_to_retry()
    {
        relay.IsStopping.Returns(true);

        var response = await ExecuteAsync(await RouteAsync(owner: Here));

        ranHere.Should().Be(0, "work started now could outlive the plugin host");
        response.ShouldAskToRetry();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stopping_process_adopts_no_flow_and_asks_the_caller_to_retry(bool ownerRecorded)
    {
        relay.IsStopping.Returns(true);
        Answer(new ReplicaRelayOutcome.TargetGone());

        var response = await ExecuteAsync(await RouteAsync(owner: ownerRecorded ? Peer : null));

        adoptedFrom.Should().BeEmpty("an adopted flow would be owned by a process about to go");
        ranHere.Should().Be(0);
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task A_fenced_owner_runs_no_step_of_its_flow_and_continues_it_after_readmission()
    {
        eligibility.Fence();

        var fenced = await ExecuteAsync(await RouteAsync(owner: Here));

        ranHere.Should().Be(0, "a fenced replica takes no step");
        fenced.ShouldAskToRetry();
        adoptedFrom.Should().BeEmpty("the flow is still this process's own");
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);

        eligibility.TryReadmit(eligibility.Fences).Should().BeTrue();
        var readmitted = await ExecuteAsync(await RouteAsync(owner: Here));

        ranHere.Should().Be(1, "the same process continues its flow once it is readmitted");
        readmitted.Status.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_fenced_process_adopts_no_flow_and_asks_the_caller_to_retry(bool ownerRecorded)
    {
        eligibility.Fence();
        Answer(new ReplicaRelayOutcome.TargetGone());

        var response = await ExecuteAsync(await RouteAsync(owner: ownerRecorded ? Peer : null));

        adoptedFrom.Should().BeEmpty("a fenced process may not take a flow over, and a peer can");
        ranHere.Should().Be(0);
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task A_fenced_process_still_forwards_a_submit_of_a_peers_flow()
    {
        eligibility.Fence();
        Answer(new ReplicaRelayOutcome.Answered(Router().ToReply(new OkObjectResult(new { }))));

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        response.Status.Should().Be(StatusCodes.Status200OK, "forwarding runs no step here");
        await relay.ReceivedWithAnyArgs(1).SendAsync(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_flow_owned_by_a_peer_answers_with_the_peers_reply_and_runs_nothing_here()
    {
        var peerAnswer = new ObjectResult(new ProblemDetails { Status = 410, Detail = "expired" }) { StatusCode = 410 };
        Answer(new ReplicaRelayOutcome.Answered(Router().ToReply(peerAnswer)));

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0);
        adoptedFrom.Should().BeEmpty();
        response.Status.Should().Be(410);
        response.ContentType.Should().StartWith("application/problem+json");
        JsonElement.Parse(response.Body).GetProperty("detail").GetString().Should().Be("expired");
    }

    [Fact]
    public async Task A_forwarded_submit_gives_the_owner_longer_than_the_owners_own_submit_timeout()
    {
        TimeSpan budget = default;
        relay.SendAsync(Peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Do<TimeSpan>(b => budget = b), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.Answered(Router().ToReply(new OkObjectResult(new { }))));

        await RouteAsync(owner: Peer);

        budget.Should().BeGreaterThan(SubmitTimeout, "the owner's own timeout answer must arrive before the peer gives up");
    }

    [Fact]
    public async Task A_forwarded_submit_gives_up_on_an_owner_that_does_not_take_it_long_before_the_owner_would_answer()
    {
        TimeSpan budget = default;
        TimeSpan take = default;
        relay.SendAsync(Peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Do<TimeSpan>(b => budget = b), Arg.Do<TimeSpan>(t => take = t), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.NotTaken());

        await RouteAsync(owner: Peer);

        take.Should().BePositive().And.BeLessThan(budget, "an owner that cannot take the submit is not waited on for its answer budget");
    }

    [Fact]
    public async Task A_flow_whose_owner_is_gone_is_adopted_from_that_owner_and_runs_here()
    {
        Answer(new ReplicaRelayOutcome.TargetGone());

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        adoptedFrom.Should().Equal(Peer);
        ranHere.Should().Be(1);
        response.Status.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task A_flow_with_no_recorded_owner_is_adopted_and_runs_here()
    {
        await RouteAsync(owner: null);

        adoptedFrom.Should().Equal([(ReplicaProcess?)null]);
        ranHere.Should().Be(1);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task A_process_that_begins_to_stop_while_adopting_runs_nothing_and_asks_the_caller_to_retry()
    {
        Answer(new ReplicaRelayOutcome.TargetGone());
        duringAdoption = () => relay.IsStopping.Returns(true);

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0, "adopting can wait for the flow's type to load, and work started after it could outlive the plugin host");
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task A_process_fenced_while_adopting_runs_nothing_and_asks_the_caller_to_retry()
    {
        Answer(new ReplicaRelayOutcome.TargetGone());
        duringAdoption = () => eligibility.Fence();

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0, "a replica fenced while it adopted runs no step of the flow it just took");
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task Losing_the_adoption_to_another_process_asks_the_caller_to_retry_and_runs_nothing_here()
    {
        Answer(new ReplicaRelayOutcome.TargetGone());
        adoptionWins = false;

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0);
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task An_owner_that_does_not_take_the_submit_in_time_keeps_the_flow_and_the_caller_is_asked_to_retry()
    {
        Answer(new ReplicaRelayOutcome.NotTaken());

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0);
        adoptedFrom.Should().BeEmpty("a busy owner is still running the flow");
        response.ShouldAskToRetry();
    }

    [Fact]
    public async Task An_owner_that_took_the_submit_and_did_not_answer_in_time_is_not_retried_behind_its_back()
    {
        Answer(new ReplicaRelayOutcome.NoAnswer());

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0);
        adoptedFrom.Should().BeEmpty("the owner may still be running the step");
        response.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        JsonElement.Parse(response.Body).GetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey).GetString()
            .Should().NotBe(ConfigFlowErrorCodes.FlowOwnerBusy, "the client repeats a submit only on that code");
    }

    [Fact]
    public async Task An_owner_whose_run_failed_answers_a_server_error_without_adopting()
    {
        Answer(new ReplicaRelayOutcome.Failed());

        var response = await ExecuteAsync(await RouteAsync(owner: Peer));

        ranHere.Should().Be(0);
        adoptedFrom.Should().BeEmpty();
        response.Status.Should().Be(StatusCodes.Status500InternalServerError);
    }

    [Fact]
    public async Task An_envelope_reaches_the_owner_as_the_request_that_arrived()
    {
        string? payload = null;
        relay.SendAsync(Peer, FlowSubmitRouter.ConfigFlowSubmit, Arg.Do<string>(p => payload = p), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.Answered(Router().ToReply(new OkObjectResult(new { }))));
        var answers = JsonSerializer.Deserialize<Dictionary<string, object?>>("""{"code":"3497-0112-332","attempt":2}""")!;
        var userId = Guid.NewGuid();

        await Router().SubmitAsync(
            FlowSubmitRouter.ConfigFlowSubmit,
            new FlowPlacement(Peer, SubmitTimeout),
            new FlowSubmitEnvelope<ConfigFlowSubmitRequest>(userId, "flow-1", new ConfigFlowSubmitRequest("pair", answers)),
            (_, _) => Task.FromResult(true),
            _ => Task.FromResult<ObjectResult>(new OkObjectResult(null)),
            CancellationToken.None);

        var received = FlowSubmitRouter.ReadEnvelope<ConfigFlowSubmitRequest>(payload!);
        received.UserId.Should().Be(userId);
        received.FlowId.Should().Be("flow-1");
        received.Request.StepId.Should().Be("pair");
        received.Request.Answers["code"].Should().BeOfType<JsonElement>().Which.GetString().Should().Be("3497-0112-332");
        received.Request.Answers["attempt"].Should().BeOfType<JsonElement>().Which.GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task A_submit_of_a_flow_that_runs_in_a_pool_is_taken_over_from_its_recorded_owner_and_run_here_without_forwarding()
    {
        var response = await ExecuteAsync(await RouteAsync(owner: Peer, roaming: true));

        response.Status.Should().Be(StatusCodes.Status200OK);
        adoptedFrom.Should().Equal(Peer);
        ranHere.Should().Be(1);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_pooled_flow_whose_takeover_lost_to_another_replica_answers_owner_busy()
    {
        adoptionWins = false;

        var response = await ExecuteAsync(await RouteAsync(owner: Peer, roaming: true));

        response.ShouldAskToRetry();
        ranHere.Should().Be(0);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
    }

    private void Answer(ReplicaRelayOutcome outcome) =>
        relay.SendAsync(Peer, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    private Task<IActionResult> RouteAsync(ReplicaProcess? owner, bool roaming = false) =>
        Router().SubmitAsync(
            FlowSubmitRouter.ConfigFlowSubmit,
            new FlowPlacement(owner, SubmitTimeout, roaming),
            new FlowSubmitEnvelope<ConfigFlowSubmitRequest>(Guid.NewGuid(), "flow-1", new ConfigFlowSubmitRequest("step", new Dictionary<string, object?>())),
            (from, _) =>
            {
                adoptedFrom.Add(from);
                duringAdoption();
                return Task.FromResult(adoptionWins);
            },
            _ =>
            {
                ranHere++;
                return Task.FromResult<ObjectResult>(new OkObjectResult(new ConfigFlowSubmitResponse { Poll = true }));
            },
            CancellationToken.None);

    private FlowSubmitRouter Router() =>
        new(relay, eligibility, Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);

    private static async Task<Response> ExecuteAsync(IActionResult result)
    {
        var services = new ServiceCollection().AddLogging().AddControllers().Services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return new Response(
            http.Response.StatusCode,
            http.Response.ContentType ?? string.Empty,
            http.Response.Headers.RetryAfter.ToString(),
            System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private sealed record Response(int Status, string ContentType, string RetryAfter, string Body)
    {
        public void ShouldAskToRetry()
        {
            Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
            RetryAfter.Should().NotBeNullOrEmpty();
            JsonElement.Parse(Body).GetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey).GetString()
                .Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy, "the client retries only on this code");
        }
    }
}
