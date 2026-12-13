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
using Reeve.Application.Plugins;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginHost.Protocol;
using Xunit;

namespace Reeve.Api.Tests.Flows;

public sealed class FlowStartRouterTests
{
    private static readonly ReplicaProcess Host = new("host", Guid.NewGuid());
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(50);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private int ranHere;

    [Fact]
    public async Task A_start_placed_here_runs_here_and_uses_no_relay()
    {
        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Here()));

        ranHere.Should().Be(1);
        response.Status.Should().Be(StatusCodes.Status200OK);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_start_placed_nowhere_answers_not_pool_host_and_runs_and_sends_nothing()
    {
        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.NoHost()));

        ranHere.Should().Be(0);
        response.ShouldBeNotPoolHost();
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_start_placed_at_a_host_is_sent_there_as_its_kind_with_the_wait_and_the_take_budget_and_runs_nothing_here()
    {
        string? kind = null;
        TimeSpan answerBudget = default, takeBudget = default;
        relay.SendAsync(Host, Arg.Do<string>(k => kind = k), Arg.Any<string>(), Arg.Do<TimeSpan>(b => answerBudget = b), Arg.Do<TimeSpan>(b => takeBudget = b), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.Answered(Router().ToReply(new OkObjectResult(new { flowId = "f" }))));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        (kind, answerBudget, takeBudget).Should().Be((FlowSubmitRouter.ConfigFlowStart, Wait + FlowSubmitRouter.ForwardingSlack, FlowSubmitRouter.TakeBudget));
        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(response.Body).GetProperty("flowId").GetString().Should().Be("f");
    }

    [Fact]
    public async Task The_reply_of_the_host_is_passed_on_with_its_status()
    {
        var refused = new ObjectResult(new ProblemDetails { Status = 429, Detail = "Too many active config flows." }) { StatusCode = 429 };
        Answer(new ReplicaRelayOutcome.Answered(Router().ToReply(refused)));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        response.Status.Should().Be(429);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString().Should().Be("Too many active config flows.");
    }

    [Fact]
    public async Task A_host_that_did_not_take_the_start_answers_owner_busy_with_a_retry_header()
    {
        Answer(new ReplicaRelayOutcome.NotTaken());

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        response.RetryAfter.Should().NotBeNullOrEmpty();
        response.ErrorCode.Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy);
    }

    [Fact]
    public async Task A_host_that_took_the_start_and_did_not_answer_gives_a_504_that_says_the_flow_may_hold_a_slot()
    {
        Answer(new ReplicaRelayOutcome.NoAnswer());

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        response.ErrorCode.Should().Be(ConfigFlowErrorCodes.FlowOwnerNoAnswer);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString()
            .Should().Be(FlowSubmitRouter.StartNoAnswerText).And.Contain("may have been started").And.Contain("slots until it expires");
    }

    [Fact]
    public async Task A_repair_start_the_host_did_not_answer_gives_a_504_that_names_the_fifteen_minutes_and_no_slot()
    {
        Answer(new ReplicaRelayOutcome.NoAnswer());

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host), FlowSubmitRouter.RepairStartNoAnswerText));

        response.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString()
            .Should().Contain("may have been started").And.Contain("15 minutes").And.NotContain("slot");
    }

    [Fact]
    public async Task A_host_whose_run_failed_answers_a_server_error()
    {
        Answer(new ReplicaRelayOutcome.Failed());

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        response.Status.Should().Be(StatusCodes.Status500InternalServerError);
        ranHere.Should().Be(0);
    }

    [Fact]
    public async Task A_host_that_is_gone_answers_not_pool_host()
    {
        Answer(new ReplicaRelayOutcome.TargetGone());

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Host(Host)));

        response.ShouldBeNotPoolHost();
        ranHere.Should().Be(0);
    }

    [Fact]
    public async Task The_envelope_reaches_the_host_as_the_request_that_arrived_and_a_member_it_does_not_know_is_refused()
    {
        string? payload = null;
        relay.SendAsync(Host, Arg.Any<string>(), Arg.Do<string>(p => payload = p), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ReplicaRelayOutcome.Answered(Router().ToReply(new OkObjectResult(new { }))));
        var userId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();

        await Router().StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            new FlowStartPlacement.Host(Host),
            new FlowStartEnvelope<ConfigFlowStartCall>(userId, ConfigFlowStartCall.Action(instanceId, "pair"), tokenId),
            FlowStartJsonContext.Config, Wait, FlowSubmitRouter.StartNoAnswerText,
            _ => Task.FromResult<ObjectResult>(new OkObjectResult(null)), CancellationToken.None);

        var received = FlowSubmitRouter.ReadStartEnvelope(payload!, FlowStartJsonContext.Config);
        (received.UserId, received.PatTokenId, received.Start).Should().Be((userId, tokenId, ConfigFlowStartCall.Action(instanceId, "pair")));
        var withExtra = payload!.Replace("\"start\":{", "\"start\":{\"extra\":1,", StringComparison.Ordinal);
        FluentActions.Invoking(() => FlowSubmitRouter.ReadStartEnvelope(withExtra, FlowStartJsonContext.Config)).Should().Throw<JsonException>();
    }

    [Fact]
    public void The_relay_waits_of_a_start_are_the_pool_call_plus_the_catch_up_where_the_type_may_have_to_wait_for_it()
    {
        var catchUp = TimeSpan.FromSeconds(20);

        FlowSubmitRouter.PooledStartWait.Should().Be(PoolDeadlines.Call);
        FlowSubmitRouter.TypeStartWait(catchUp).Should().Be(catchUp + PoolDeadlines.Call);
    }

    private void Answer(ReplicaRelayOutcome outcome) =>
        relay.SendAsync(Host, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    private Task<ActionResult> RouteAsync(FlowStartPlacement placement, string? noAnswerText = null) =>
        Router().StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            placement,
            new FlowStartEnvelope<ConfigFlowStartCall>(Guid.NewGuid(), ConfigFlowStartCall.Configuration("pool-fixture")),
            FlowStartJsonContext.Config,
            Wait,
            noAnswerText ?? FlowSubmitRouter.StartNoAnswerText,
            _ =>
            {
                ranHere++;
                return Task.FromResult<ObjectResult>(new OkObjectResult(new ConfigFlowStartResponse("f", null!)));
            },
            CancellationToken.None);

    private FlowSubmitRouter Router() =>
        new(relay, new ReplicaEligibility(), Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);

    private static async Task<Response> ExecuteAsync(IActionResult result)
    {
        var services = new ServiceCollection().AddLogging().AddControllers().Services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var body = new MemoryStream();
        http.Response.Body = body;
        await result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return new Response(
            http.Response.StatusCode,
            http.Response.Headers.RetryAfter.ToString(),
            System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    private sealed record Response(int Status, string RetryAfter, string Body)
    {
        public string? ErrorCode => JsonElement.Parse(Body).TryGetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey, out var code) ? code.GetString() : null;

        public void ShouldBeNotPoolHost()
        {
            Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
            ErrorCode.Should().Be(PluginInstanceNotPoolHostException.ErrorCode);
        }
    }
}
