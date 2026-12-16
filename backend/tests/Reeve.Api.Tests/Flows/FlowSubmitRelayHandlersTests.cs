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
using Reeve.Application.Authentication;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Application.Repairs;
using Reeve.Contracts;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Api.Tests.Flows;

public sealed class FlowSubmitRelayHandlersTests : IAsyncLifetime
{
    private readonly Dictionary<string, Func<string, CancellationToken, Task<string>>> handlers = [];
    private readonly ReplicaEligibility eligibility = new();
    private readonly IConfigFlowOrchestrator configFlows = Substitute.For<IConfigFlowOrchestrator>();
    private readonly IRepairFlowOrchestrator repairFlows = Substitute.For<IRepairFlowOrchestrator>();
    private readonly IPersonalAccessTokenService tokens = Substitute.For<IPersonalAccessTokenService>();
    private readonly HttpContextAccessor accessor = new();
    private FlowSubmitRelayHandlers hosted = null!;

    public async ValueTask InitializeAsync()
    {
        var relay = Substitute.For<IReplicaRequestRelay>();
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
            .BuildServiceProvider();
        var router = new FlowSubmitRouter(
            relay, Substitute.For<IOwnerRouter>(), eligibility, Options.Create(new Microsoft.AspNetCore.Mvc.JsonOptions()), NullLogger<FlowSubmitRouter>.Instance);
        hosted = new FlowSubmitRelayHandlers(
            relay, services.GetRequiredService<IServiceScopeFactory>(), accessor, router,
            Substitute.For<IConfigFlowEndNotifier>());
        await hosted.StartAsync(CancellationToken.None);
    }

    public ValueTask DisposeAsync()
    {
        hosted.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task An_eligible_replica_runs_a_forwarded_config_flow_submit()
    {
        configFlows.SubmitAsync(Arg.Any<Guid>(), "flow-1", "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(new ConfigFlowSubmitResult.Retry("again"));

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(), CancellationToken.None));

        reply.Status.Should().Be(StatusCodes.Status200OK);
        await configFlows.ReceivedWithAnyArgs(1).SubmitAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task A_fenced_replica_answers_a_forwarded_config_flow_submit_with_a_retry_and_runs_nothing()
    {
        eligibility.Fence();

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(), CancellationToken.None));

        reply.ShouldAskToRetry();
        await configFlows.DidNotReceiveWithAnyArgs().SubmitAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task A_fenced_replica_answers_a_forwarded_repair_flow_submit_with_a_retry_and_runs_nothing()
    {
        eligibility.Fence();
        var payload = JsonSerializer.Serialize(
            new FlowSubmitEnvelope<RepairFlowSubmitRequest>(Guid.NewGuid(), "flow-1", new RepairFlowSubmitRequest("step", new Dictionary<string, object?>())),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var reply = Parse(await handlers[FlowSubmitRouter.RepairFlowSubmit](payload, CancellationToken.None));

        reply.ShouldAskToRetry();
        await repairFlows.DidNotReceiveWithAnyArgs().SubmitAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task A_readmitted_replica_runs_the_forwarded_submit_again()
    {
        eligibility.Fence();
        eligibility.TryReadmit(eligibility.Fences).Should().BeTrue();
        configFlows.SubmitAsync(Arg.Any<Guid>(), "flow-1", "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(new ConfigFlowSubmitResult.Retry("again"));

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(), CancellationToken.None));

        reply.Status.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task A_forwarded_config_flow_step_the_owner_lost_to_a_peer_meanwhile_answers_a_retry()
    {
        configFlows.SubmitAsync(Arg.Any<Guid>(), "flow-1", "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<Task<ConfigFlowSubmitResult>>(_ => throw new FlowOwnerLostException("flow-1"));

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(), CancellationToken.None));

        reply.ShouldAskToRetry();
    }

    [Fact]
    public async Task A_forwarded_repair_flow_step_the_owner_lost_to_a_peer_meanwhile_answers_a_retry()
    {
        repairFlows.SubmitAsync(Arg.Any<Guid>(), "flow-1", "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns<Task<RepairFlowSubmitResult>>(_ => throw new FlowOwnerLostException("flow-1"));
        var payload = JsonSerializer.Serialize(
            new FlowSubmitEnvelope<RepairFlowSubmitRequest>(Guid.NewGuid(), "flow-1", new RepairFlowSubmitRequest("step", new Dictionary<string, object?>())),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var reply = Parse(await handlers[FlowSubmitRouter.RepairFlowSubmit](payload, CancellationToken.None));

        reply.ShouldAskToRetry();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_forwarded_submit_runs_as_the_caller_it_was_made_by(bool withToken)
    {
        var userId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        tokens.ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, Arg.Any<CancellationToken>())
            .Returns(PatResolveResult.Success(tokenId, TokenPrincipal(userId, tokenId)));
        ClaimsPrincipal? caller = null;
        configFlows.SubmitAsync(userId, "flow-1", "step", Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                caller = accessor.HttpContext!.User;
                return new ConfigFlowSubmitResult.Retry("again");
            });

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(userId, withToken ? tokenId : null), CancellationToken.None));

        reply.Status.Should().Be(StatusCodes.Status200OK);
        caller!.FindFirst(ClaimTypes.NameIdentifier)!.Value.Should().Be(userId.ToString());
        caller.HasClaim(PatScopeClaims.TokenIdClaim, tokenId.ToString()).Should().Be(withToken);
        caller.FindAll(AuthenticationConstants.PermissionsClaim).Select(claim => claim.Value)
            .Should().BeEquivalentTo(withToken ? ["integrations.manage"] : Array.Empty<string>());
    }

    public enum TokenAnswer { Revoked, OtherUser }

    [Theory]
    [InlineData(TokenAnswer.Revoked)]
    [InlineData(TokenAnswer.OtherUser)]
    public async Task A_forwarded_submit_whose_token_no_longer_names_the_caller_is_refused(TokenAnswer answer)
    {
        var userId = Guid.NewGuid();
        var tokenId = Guid.NewGuid();
        tokens.ResolveByIdAsync(tokenId, PatAuthenticationDefaults.SchemeName, Arg.Any<CancellationToken>())
            .Returns(answer == TokenAnswer.Revoked
                ? PatResolveResult.Failure(PatRejectionReason.Revoked, tokenId)
                : PatResolveResult.Success(tokenId, TokenPrincipal(Guid.NewGuid(), tokenId)));

        var reply = Parse(await handlers[FlowSubmitRouter.ConfigFlowSubmit](ConfigPayload(userId, tokenId), CancellationToken.None));

        reply.Status.Should().Be(StatusCodes.Status401Unauthorized);
        await configFlows.DidNotReceiveWithAnyArgs().SubmitAsync(default, default!, default!, default!, default);
    }

    private static ClaimsPrincipal TokenPrincipal(Guid userId, Guid tokenId) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
        new Claim(AuthenticationConstants.PermissionsClaim, "integrations.manage"),
        new Claim(PatScopeClaims.TokenIdClaim, tokenId.ToString()),
    ], PatAuthenticationDefaults.SchemeName));

    private static string ConfigPayload(Guid? userId = null, Guid? tokenId = null) => JsonSerializer.Serialize(
        new FlowSubmitEnvelope<ConfigFlowSubmitRequest>(userId ?? Guid.NewGuid(), "flow-1", new ConfigFlowSubmitRequest("step", new Dictionary<string, object?>()), tokenId),
        new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static Reply Parse(string json)
    {
        var parsed = JsonSerializer.Deserialize<FlowSubmitReply>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        return new Reply(parsed.Status, parsed.Body);
    }

    private sealed record Reply(int Status, string Body)
    {
        public void ShouldAskToRetry()
        {
            Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
            JsonElement.Parse(Body).GetProperty(ConfigFlowErrorCodes.ErrorCodeExtensionKey).GetString()
                .Should().Be(ConfigFlowErrorCodes.FlowOwnerBusy, "a forwarded submit's client retries on the code alone");
        }
    }
}
