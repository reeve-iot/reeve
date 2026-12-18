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
    private const string Pool = "garage";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(50);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly IOwnerRouter owners = Substitute.For<IOwnerRouter>();
    private int ranHere;

    [Fact]
    public async Task A_start_placed_here_runs_here_and_asks_no_owner()
    {
        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.Here()));

        ranHere.Should().Be(1);
        response.Status.Should().Be(StatusCodes.Status200OK);
        await owners.DidNotReceiveWithAnyArgs().AskOwnerAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task A_start_for_a_supervised_instance_is_refused_400_with_its_cause_and_neither_runs_here_nor_asks_an_owner()
    {
        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.SupervisedInstance(Guid.NewGuid())));

        response.Status.Should().Be(StatusCodes.Status400BadRequest);
        response.ErrorCode.Should().Be(FlowSubmitRouter.SupervisedInstanceCode);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString().Should().Be(FlowSubmitRouter.SupervisedInstanceText);
        ranHere.Should().Be(0);
        await owners.DidNotReceiveWithAnyArgs().AskOwnerAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task A_start_placed_at_a_pool_host_asks_the_owner_of_the_pool_with_its_kind_the_wait_and_the_take_budget_and_runs_nothing_here()
    {
        OwnerKey? key = null;
        string? kind = null;
        OwnerBudget? budget = null;
        owners.AskOwnerAsync(Arg.Do<OwnerKey>(k => key = k), Arg.Do<string>(k => kind = k), Arg.Any<string>(), Arg.Do<OwnerBudget>(b => budget = b), Arg.Any<CancellationToken>())
            .Returns(new OwnerAnswer.Ran(Router().ToReply(new OkObjectResult(new { flowId = "f" }))));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        key.Should().Be(PoolHostKey.Of(Pool));
        kind.Should().Be(FlowSubmitRouter.ConfigFlowStart);
        budget.Should().Be(new OwnerBudget(Wait + FlowSubmitRouter.ForwardingSlack, FlowSubmitRouter.TakeBudget, PoolHostKey.OwnerWait));
        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(response.Body).GetProperty("flowId").GetString().Should().Be("f");
    }

    [Fact]
    public async Task The_reply_of_the_host_is_passed_on_with_its_status()
    {
        var refused = new ObjectResult(new ProblemDetails { Status = 429, Detail = "Too many active config flows." }) { StatusCode = 429 };
        Answer(new OwnerAnswer.Ran(Router().ToReply(refused)));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        response.Status.Should().Be(429);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString().Should().Be("Too many active config flows.");
    }

    [Fact]
    public async Task A_pool_host_that_did_not_take_the_start_answers_owner_busy_with_a_retry_header()
    {
        Answer(new OwnerAnswer.NotRun(OwnerNotRunReason.NotTaken));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        response.RetryAfter.Should().NotBeNullOrEmpty();
        response.ErrorCode.Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy);
    }

    [Fact]
    public async Task A_pool_host_that_took_the_start_and_did_not_answer_gives_a_504_that_says_the_flow_may_hold_a_slot()
    {
        Answer(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        ranHere.Should().Be(0);
        response.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        response.ErrorCode.Should().Be(ConfigFlowErrorCodes.FlowOwnerNoAnswer);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString()
            .Should().Be(FlowSubmitRouter.StartNoAnswerText).And.Contain("may have been started").And.Contain("slots until it expires");
    }

    [Fact]
    public async Task A_repair_start_the_pool_host_did_not_answer_gives_a_504_that_names_the_fifteen_minutes_and_no_slot()
    {
        Answer(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.NoAnswer));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool), FlowSubmitRouter.RepairStartNoAnswerText));

        response.Status.Should().Be(StatusCodes.Status504GatewayTimeout);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString()
            .Should().Contain("may have been started").And.Contain("15 minutes").And.NotContain("slot");
    }

    [Fact]
    public async Task A_pool_host_whose_run_failed_answers_a_server_error()
    {
        Answer(new OwnerAnswer.Unconfirmed(OwnerUnconfirmedReason.Fault));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        response.Status.Should().Be(StatusCodes.Status500InternalServerError);
        ranHere.Should().Be(0);
    }

    [Fact]
    public async Task A_start_too_large_for_the_relay_answers_413_and_says_nothing_was_started()
    {
        Answer(new OwnerAnswer.NotRun(OwnerNotRunReason.TooLarge));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        response.Status.Should().Be(StatusCodes.Status413PayloadTooLarge);
        JsonElement.Parse(response.Body).GetProperty("detail").GetString().Should().Be(FlowSubmitRouter.StartTooLargeText);
        ranHere.Should().Be(0);
    }

    [Fact]
    public async Task A_pool_no_replica_owns_answers_not_pool_host()
    {
        Answer(new OwnerAnswer.NotRun(OwnerNotRunReason.NoOwner));

        var response = await ExecuteAsync(await RouteAsync(new FlowStartPlacement.PoolHost(Pool)));

        response.ShouldBeNotPoolHost();
        ranHere.Should().Be(0);
    }

    [Fact]
    public async Task The_envelope_reaches_the_pool_host_as_the_request_that_arrived_and_a_member_it_does_not_know_is_refused()
    {
        string? payload = null;
        owners.AskOwnerAsync(Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Do<string>(p => payload = p), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(new OwnerAnswer.Ran(Router().ToReply(new OkObjectResult(new { }))));
        var userId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();

        await Router().StartAsync(
            FlowSubmitRouter.ConfigFlowStart,
            new FlowStartPlacement.PoolHost(Pool),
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

        FlowSubmitRouter.TypeStartWait(catchUp).Should().Be(catchUp + PoolDeadlines.Call);
    }

    private void Answer(OwnerAnswer answer) =>
        owners.AskOwnerAsync(Arg.Any<OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns(answer);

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
        new(relay, owners, new ReplicaEligibility(), Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);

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
