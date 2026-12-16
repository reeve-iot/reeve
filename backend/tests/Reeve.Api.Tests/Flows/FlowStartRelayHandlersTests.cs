using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Flows;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Authentication;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Contracts;
using Reeve.Domain.Alerts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Cluster;
using Reeve.PluginAbstractions.Configuration;
using Xunit;
using IAuthorizationService = Reeve.Application.Authorization.IAuthorizationService;

namespace Reeve.Api.Tests.Flows;

public sealed class FlowStartRelayHandlersTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 10, 9, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly Dictionary<string, Func<string, CancellationToken, Task<string>>> handlers = [];
    private readonly ReplicaEligibility eligibility = new();
    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly IConfigFlowOrchestrator configFlows = Substitute.For<IConfigFlowOrchestrator>();
    private readonly IRepairFlowOrchestrator repairFlows = Substitute.For<IRepairFlowOrchestrator>();
    private readonly IPersonalAccessTokenService tokens = Substitute.For<IPersonalAccessTokenService>();
    private readonly IAuthorizationService authorization = Substitute.For<IAuthorizationService>();
    private readonly IAlertQuery alertQuery = Substitute.For<IAlertQuery>();
    private readonly HttpContextAccessor accessor = new();
    private readonly Guid userId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid alertId = Guid.NewGuid();
    private readonly ConfigFlowStep step = ConfigFlowStep.Form("s1", "First", []);
    private FlowSubmitRelayHandlers hosted = null!;

    public async ValueTask InitializeAsync()
    {
        relay.Handle(Arg.Any<string>(), Arg.Any<Func<string, CancellationToken, Task<string>>>())
            .Returns(call =>
            {
                handlers[call.ArgAt<string>(0)] = call.ArgAt<Func<string, CancellationToken, Task<string>>>(1);
                return Substitute.For<IDisposable>();
            });
        var services = new ServiceCollection()
            .AddSingleton(configFlows)
            .AddSingleton(repairFlows)
            .AddSingleton(tokens)
            .AddSingleton(authorization)
            .AddSingleton(alertQuery)
            .BuildServiceProvider();
        var router = new FlowSubmitRouter(
            relay, Substitute.For<IOwnerRouter>(), eligibility, Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);
        hosted = new FlowSubmitRelayHandlers(
            relay, services.GetRequiredService<IServiceScopeFactory>(), accessor, router, Substitute.For<IConfigFlowEndNotifier>());
        await hosted.StartAsync(CancellationToken.None);
        Permissions(PermissionCodes.IntegrationsManage);
        configFlows.StartAsync(userId, "pool-fixture", Arg.Any<CancellationToken>()).Returns(("flow-c", step));
        configFlows.StartOptionsFlowAsync(userId, instanceId, Arg.Any<CancellationToken>()).Returns(("flow-o", step));
        configFlows.StartActionFlowAsync(userId, instanceId, "pair", Arg.Any<CancellationToken>()).Returns(("flow-a", step));
        repairFlows.StartAsync(userId, alertId, Arg.Any<CancellationToken>()).Returns(new RepairFlowStartResult("flow-r", step));
        alertQuery.GetAsync(Arg.Any<AlertViewer>(), alertId, Arg.Any<CancellationToken>()).Returns(Item("plugin.issue"));
    }

    public ValueTask DisposeAsync()
    {
        hosted.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_forwarded_configuration_start_runs_the_start_here_and_answers_its_reply_unchanged()
    {
        var reply = await ConfigAsync(ConfigFlowStartCall.Configuration("pool-fixture"));

        reply.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(reply.Body).GetProperty("flowId").GetString().Should().Be("flow-c");
        await configFlows.Received(1).StartAsync(userId, "pool-fixture", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_forwarded_options_start_runs_the_options_start_of_its_instance()
    {
        var reply = await ConfigAsync(ConfigFlowStartCall.Options(instanceId));

        reply.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(reply.Body).GetProperty("flowId").GetString().Should().Be("flow-o");
    }

    [Fact]
    public async Task A_forwarded_action_start_runs_the_action_start_of_its_instance()
    {
        var reply = await ConfigAsync(ConfigFlowStartCall.Action(instanceId, "pair"));

        reply.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(reply.Body).GetProperty("flowId").GetString().Should().Be("flow-a");
    }

    [Fact]
    public async Task A_forwarded_start_that_the_orchestrator_refuses_answers_the_refusal_of_the_start_here()
    {
        configFlows.StartAsync(userId, "pool-fixture", Arg.Any<CancellationToken>())
            .Returns<Task<(string, ConfigFlowStep)>>(_ => throw new ConfigFlowCapExceededException(userId, 5));

        var reply = await ConfigAsync(ConfigFlowStartCall.Configuration("pool-fixture"));

        reply.Status.Should().Be(StatusCodes.Status429TooManyRequests);
    }

    [Fact]
    public async Task A_forwarded_start_that_names_nothing_to_start_is_refused_and_runs_nothing()
    {
        var reply = await ConfigAsync(new ConfigFlowStartCall(ConfigFlowStartKind.Action, null, instanceId, null));

        reply.Status.Should().Be(StatusCodes.Status400BadRequest);
        await configFlows.DidNotReceiveWithAnyArgs().StartActionFlowAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_fenced_replica_answers_a_forwarded_start_with_a_retry_and_runs_nothing()
    {
        eligibility.Fence();

        var config = await ConfigAsync(ConfigFlowStartCall.Configuration("pool-fixture"));
        var repair = await RepairAsync();

        config.ShouldAskToRetry();
        repair.ShouldAskToRetry();
        await configFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default!, default);
        await repairFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default, default);
    }

    [Fact]
    public async Task A_forwarded_start_runs_as_the_caller_it_was_made_by_and_never_relays_again()
    {
        ClaimsPrincipal? caller = null;
        configFlows.StartAsync(userId, "pool-fixture", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                caller = accessor.HttpContext!.User;
                return ("flow-c", step);
            });

        await ConfigAsync(ConfigFlowStartCall.Configuration("pool-fixture"));

        caller!.FindFirst(ClaimTypes.NameIdentifier)!.Value.Should().Be(userId.ToString());
        accessor.HttpContext.Should().BeNull("the caller is not left behind");
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default, default);
        await relay.DidNotReceiveWithAnyArgs().SendAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task A_forwarded_start_whose_token_no_longer_names_the_caller_is_refused()
    {
        var tokenId = Guid.NewGuid();
        tokens.ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Failure(PatRejectionReason.Revoked, tokenId));

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowStart](
            Serialize(new FlowStartEnvelope<ConfigFlowStartCall>(userId, ConfigFlowStartCall.Configuration("pool-fixture"), tokenId)), CancellationToken.None));

        reply.Status.Should().Be(StatusCodes.Status401Unauthorized);
        await configFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default!, default);
    }

    [Theory]
    [InlineData(ConfigFlowStartKind.Configuration)]
    [InlineData(ConfigFlowStartKind.Options)]
    [InlineData(ConfigFlowStartKind.Action)]
    public async Task A_forwarded_start_of_a_caller_without_the_integrations_permission_is_refused_and_runs_nothing(ConfigFlowStartKind kind)
    {
        Permissions(PermissionCodes.SecretsBind);
        var call = kind switch
        {
            ConfigFlowStartKind.Configuration => ConfigFlowStartCall.Configuration("pool-fixture"),
            ConfigFlowStartKind.Options => ConfigFlowStartCall.Options(instanceId),
            _ => ConfigFlowStartCall.Action(instanceId, "pair"),
        };

        var reply = await ConfigAsync(call);

        reply.Status.Should().Be(StatusCodes.Status403Forbidden);
        await configFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default!, default);
        await configFlows.DidNotReceiveWithAnyArgs().StartOptionsFlowAsync(default, default, default);
        await configFlows.DidNotReceiveWithAnyArgs().StartActionFlowAsync(default, default, default!, default);
    }

    [Fact]
    public async Task A_forwarded_repair_start_checks_the_act_permission_of_the_kind_of_its_alert_and_runs_the_start_here()
    {
        var reply = await RepairAsync();

        reply.Status.Should().Be(StatusCodes.Status200OK);
        JsonElement.Parse(reply.Body).GetProperty("flowId").GetString().Should().Be("flow-r");
        await alertQuery.Received(1).GetAsync(
            Arg.Is<AlertViewer>(viewer => viewer.UserId == userId && viewer.PermissionCodes.Contains(PermissionCodes.IntegrationsManage)), alertId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_forwarded_repair_start_of_a_caller_who_may_not_act_on_the_alert_is_refused_and_starts_nothing()
    {
        Permissions(PermissionCodes.SecretsBind);

        var reply = await RepairAsync();

        reply.Status.Should().Be(StatusCodes.Status403Forbidden);
        await repairFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default, default);
    }

    [Fact]
    public async Task A_forwarded_repair_start_of_an_alert_the_caller_cannot_see_is_not_found()
    {
        alertQuery.GetAsync(Arg.Any<AlertViewer>(), alertId, Arg.Any<CancellationToken>()).Returns((AlertListItem?)null);

        var reply = await RepairAsync();

        reply.Status.Should().Be(StatusCodes.Status404NotFound);
        await repairFlows.DidNotReceiveWithAnyArgs().StartAsync(default, default, default);
    }

    private void Permissions(params string[] codes) =>
        authorization.GetPermissionCodesAsync(userId, Arg.Any<CancellationToken>()).Returns(codes);

    private async Task<Reply> ConfigAsync(ConfigFlowStartCall call) =>
        Parse(await handlers[FlowSubmitRouter.ConfigFlowStart](Serialize(new FlowStartEnvelope<ConfigFlowStartCall>(userId, call)), CancellationToken.None));

    private async Task<Reply> RepairAsync() =>
        Parse(await handlers[FlowSubmitRouter.RepairFlowStart](Serialize(new FlowStartEnvelope<RepairFlowStartCall>(userId, new RepairFlowStartCall(alertId))), CancellationToken.None));

    private static string Serialize(FlowStartEnvelope<ConfigFlowStartCall> envelope) =>
        JsonSerializer.Serialize(envelope, FlowStartJsonContext.Config);

    private static string Serialize(FlowStartEnvelope<RepairFlowStartCall> envelope) =>
        JsonSerializer.Serialize(envelope, FlowStartJsonContext.Repair);

    private static AlertListItem Item(string kind) => new(
        new AlertRecord(Guid.NewGuid(), "fp", kind, new Dictionary<string, string>(), null, IssueSeverity.Error, AlertLifecycle.Condition,
            new AlertPayload("msg", null, null, "flow", null), true, AlertState.Open, 1, 1, Now, Now, null, 1, Now, null, null, null, null),
        true, false, []);

    private static Reply Parse(string json)
    {
        var parsed = JsonSerializer.Deserialize<FlowSubmitReply>(json, Web)!;
        return new Reply(parsed.Status, parsed.Body);
    }

    private sealed record Reply(int Status, string Body)
    {
        public void ShouldAskToRetry()
        {
            Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
            JsonElement.Parse(Body).GetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey).GetString().Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy);
        }
    }
}
