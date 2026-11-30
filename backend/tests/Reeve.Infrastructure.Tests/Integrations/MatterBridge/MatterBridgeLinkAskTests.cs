using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Integrations;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Ask;
using Reeve.Infrastructure.Tests.Cluster.Ask;
using Reeve.Infrastructure.Cluster.OwnedUnits;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Tests.Persistence;
using Reeve.MatterBridge.Protocol;
using Xunit;

namespace Reeve.Infrastructure.Tests.Integrations.MatterBridge;

public sealed class MatterBridgeLinkAskTests
{
    private const string Local = "replica-a";
    private const string Owner = "replica-b";

    private readonly IMatterBridgeIntegrationHost host = Substitute.For<IMatterBridgeIntegrationHost>();
    private readonly EphemeralDataProtectionProvider keys = new();
    private readonly ReplicaRelayEnvelope envelope;
    private readonly RoutingLinkAsk ask = new();

    public MatterBridgeLinkAskTests()
    {
        envelope = new ReplicaRelayEnvelope(keys);
        ask.Owner = MatterBridgeLinkAskKit.Handler(host, envelope, Owner);
    }

    private MatterBridgeLinkClient Client() => MatterBridgeLinkAskKit.Client(ask, envelope, Local);

    [Fact]
    public async Task Holder_names_the_owner_once_its_link_is_built()
    {
        host.LinkRunning.Returns(true);

        var holder = await Client().FindHolderAsync(CancellationToken.None);

        holder.Should().Be(new MatterBridgeLinkHolder(MatterBridgeHolderKind.Elsewhere, Owner));
    }

    [Fact]
    public async Task Holder_answers_no_holder_while_the_tenure_is_held_but_the_link_is_not_built()
    {
        host.LinkRunning.Returns(false);

        var holder = await Client().FindHolderAsync(CancellationToken.None);

        holder.Should().Be(MatterBridgeLinkHolder.None);
    }

    [Fact]
    public async Task Holder_on_this_very_replica_is_here()
    {
        host.LinkRunning.Returns(true);
        ask.Owner = MatterBridgeLinkAskKit.Handler(host, envelope, Local);

        var holder = await Client().FindHolderAsync(CancellationToken.None);

        holder.Should().Be(MatterBridgeLinkHolder.Here);
    }

    [Fact]
    public async Task A_verb_confirmed_by_the_bridge_carries_its_state()
    {
        var fresh = new MatterBridgeCommissioningState(false, true, 0xFFF1, 0x8001, QrCodePayload: "MT:FRESH");
        host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Returns(fresh);

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("open-window"), CancellationToken.None);

        reply.Outcome.Should().Be(AskOutcome.Answered);
        reply.Answer.Should().Be(new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed, fresh));
    }

    [Fact]
    public async Task Remove_fabric_and_resync_run_on_the_host_and_answer_without_a_state()
    {
        var remove = await Client().AskAsync(new MatterBridgeCommissioningRequest("remove-fabric", 3), CancellationToken.None);
        var resync = await Client().AskAsync(new MatterBridgeCommissioningRequest("resync"), CancellationToken.None);

        remove.Answer.Should().Be(new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed));
        resync.Answer.Should().Be(new MatterBridgeLinkAnswer(MatterBridgeLinkResult.Confirmed));
        await host.Received(1).RemoveFabricAsync(3, Arg.Any<CancellationToken>());
        await host.Received(1).ResyncExposureAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_verb_on_a_tenure_whose_link_is_not_up_answers_not_connected()
    {
        host.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("not started"));

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("rotate"), CancellationToken.None);

        reply.Answer!.Result.Should().Be(MatterBridgeLinkResult.NotConnected);
    }

    [Fact]
    public async Task A_verb_on_a_tenure_lost_before_the_handler_acts_runs_nothing()
    {
        ask.Tenure.Revoke();

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("remove-fabric", 3), CancellationToken.None);

        reply.Answer!.Result.Should().Be(MatterBridgeLinkResult.NotOwner);
        await host.DidNotReceiveWithAnyArgs().RemoveFabricAsync(default, default);
    }

    [Fact]
    public async Task A_tenure_lost_inside_the_verb_is_unconfirmed_not_owner_and_not_a_missing_link()
    {
        host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Throws(new OwnershipLostException());

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("open-window"), CancellationToken.None);

        reply.Answer!.Result.Should().Be(MatterBridgeLinkResult.Unconfirmed);
    }

    [Fact]
    public async Task A_bridge_that_does_not_confirm_answers_unconfirmed()
    {
        host.RemoveFabricAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Throws(new MatterBridgeCommandUnconfirmedException("silent"));

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("remove-fabric", 3), CancellationToken.None);

        reply.Answer!.Result.Should().Be(MatterBridgeLinkResult.Unconfirmed);
    }

    [Theory]
    [InlineData(ContentionFailures.Ef10Query)]
    [InlineData(ContentionFailures.Ef11Query)]
    public async Task A_verb_that_meets_a_database_fault_answers_failed_not_not_connected(string shape)
    {
        host.ResyncExposureAsync(Arg.Any<CancellationToken>()).Throws(ContentionFailures.ConnectionLost(shape));
        var handler = MatterBridgeLinkAskKit.Handler(host, envelope, Owner);
        var request = Sealed(new MatterBridgeCommissioningRequest("resync"));

        var answerBytes = await handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", request.Bytes) { Owner = ask.Tenure }, CancellationToken.None);

        envelope.OpenAnswer(answerBytes, request.Id)!.Status.Should().Be(ReplicaRelayStatus.Failed);
    }

    [Fact]
    public async Task A_verb_that_throws_answers_failed_and_no_text_crosses()
    {
        host.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).Throws(new ApplicationException("secret-marker"));
        var handler = MatterBridgeLinkAskKit.Handler(host, envelope, Owner);
        var request = Sealed(new MatterBridgeCommissioningRequest("rotate"));

        var answerBytes = await handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", request.Bytes) { Owner = ask.Tenure }, CancellationToken.None);

        var answer = envelope.OpenAnswer(answerBytes, request.Id)!;
        answer.Status.Should().Be(ReplicaRelayStatus.Failed);
        answer.Body.Should().BeNull();
    }

    [Fact]
    public async Task A_failure_answer_that_cannot_be_sealed_returns_empty_and_the_caller_reads_it_as_failed()
    {
        host.RotatePairingCodeAsync(Arg.Any<CancellationToken>()).Throws(new ApplicationException("secret-marker"));
        var handler = MatterBridgeLinkAskKit.Handler(host, new ReplicaRelayEnvelope(new AnswerSealFailsProvider(keys)), Owner);
        var request = Sealed(new MatterBridgeCommissioningRequest("rotate"));

        var answerBytes = await handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", request.Bytes) { Owner = ask.Tenure }, CancellationToken.None);

        answerBytes.IsEmpty.Should().BeTrue();
        envelope.OpenAnswer(answerBytes, request.Id).Should().BeNull();
    }

    [Fact]
    public async Task An_unknown_verb_and_a_request_that_does_not_open_answer_failed()
    {
        var handler = MatterBridgeLinkAskKit.Handler(host, envelope, Owner);
        var unknown = Sealed(new MatterBridgeCommissioningRequest("detonate"));

        var unknownAnswer = await handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", unknown.Bytes) { Owner = ask.Tenure }, CancellationToken.None);
        var garbled = await handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", Encoding.UTF8.GetBytes("not sealed")) { Owner = ask.Tenure }, CancellationToken.None);

        envelope.OpenAnswer(unknownAnswer, unknown.Id)!.Status.Should().Be(ReplicaRelayStatus.Failed);
        envelope.OpenAnswer(garbled, Guid.Empty)!.Status.Should().Be(ReplicaRelayStatus.Failed);
    }

    [Fact]
    public async Task A_cancelled_tenure_ends_the_handler_with_the_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        host.OpenCommissioningWindowAsync(Arg.Any<CancellationToken>()).Returns<MatterBridgeCommissioningState?>(_ =>
        {
            cancelled.Cancel();
            throw new OperationCanceledException(cancelled.Token);
        });
        var handler = MatterBridgeLinkAskKit.Handler(host, envelope, Owner);
        var request = Sealed(new MatterBridgeCommissioningRequest("open-window"));

        var run = () => handler.HandleAsync(new AskRequest("matter-bridge-link", "matter-bridge-link", request.Bytes) { Owner = ask.Tenure }, cancelled.Token);

        await run.Should().ThrowAsync<OperationCanceledException>("the library answers OwnerLost for a tenure that ended under the handler");
    }

    [Theory]
    [InlineData(RoutingLinkAsk.AskMode.NoOwner, MatterBridgeHolderKind.None)]
    [InlineData(RoutingLinkAsk.AskMode.NotTaken, MatterBridgeHolderKind.Undetermined)]
    [InlineData(RoutingLinkAsk.AskMode.TakenUnanswered, MatterBridgeHolderKind.Undetermined)]
    [InlineData(RoutingLinkAsk.AskMode.OwnerLost, MatterBridgeHolderKind.Undetermined)]
    [InlineData(RoutingLinkAsk.AskMode.AnsweredWithError, MatterBridgeHolderKind.Undetermined)]
    [InlineData(RoutingLinkAsk.AskMode.Throw, MatterBridgeHolderKind.Undetermined)]
    public async Task The_holder_question_reads_every_ask_ending(RoutingLinkAsk.AskMode mode, MatterBridgeHolderKind expected)
    {
        ask.Mode = mode;

        var holder = await Client().FindHolderAsync(CancellationToken.None);

        holder.Kind.Should().Be(expected, "only a missing owner means no holder; a question that was not answered says nothing");
    }

    [Fact]
    public async Task The_holder_question_is_bounded_and_a_verb_gets_its_own_budget()
    {
        await Client().FindHolderAsync(CancellationToken.None);
        await Client().AskAsync(new MatterBridgeCommissioningRequest("resync"), CancellationToken.None);

        ask.Asks.Select(a => a.Timeout).Should().Equal(MatterBridgeLinkAsk.HolderBudget, MatterBridgeLinkAsk.VerbBudget);
        ask.Asks.Should().NotBeEmpty().And.OnlyContain(a => a.Kind == MatterBridgeLinkOwnedUnit.Key && a.Key == MatterBridgeLinkOwnedUnit.Key);
    }

    [Fact]
    public async Task A_verb_whose_answer_does_not_open_reads_as_a_failed_answer()
    {
        ask.Owner = new RawAnswerHandler(Encoding.UTF8.GetBytes("not an envelope"));

        var reply = await Client().AskAsync(new MatterBridgeCommissioningRequest("resync"), CancellationToken.None);

        reply.Should().Be(new MatterBridgeLinkReply(AskOutcome.Answered, null));
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_the_cancellation_and_not_an_outcome()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var run = () => Client().AskAsync(new MatterBridgeCommissioningRequest("resync"), cancelled.Token);

        await run.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_request_is_sealed_so_the_action_is_not_readable_on_the_wire()
    {
        var seen = new List<byte[]>();
        ask.Owner = new RecordingHandler(seen, MatterBridgeLinkAskKit.Handler(host, envelope, Owner));

        await Client().AskAsync(new MatterBridgeCommissioningRequest("remove-fabric", 3), CancellationToken.None);

        Encoding.UTF8.GetString(seen.Single()).Should().NotContain("remove-fabric");
    }

    private (Guid Id, ReadOnlyMemory<byte> Bytes) Sealed(MatterBridgeCommissioningRequest request)
    {
        var relayRequest = new ReplicaRelayRequest(
            Guid.NewGuid(), MatterBridgeLinkAsk.Type, null, JsonSerializer.Serialize(request, MatterBridgeLinkAsk.Json));
        return (relayRequest.Id, envelope.SealRequest(relayRequest));
    }

    private sealed class RawAnswerHandler(byte[] answer) : IAskHandler
    {
        public Task<ReadOnlyMemory<byte>> HandleAsync(AskRequest request, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>>(answer);
    }

    private sealed class RecordingHandler(List<byte[]> seen, IAskHandler inner) : IAskHandler
    {
        public Task<ReadOnlyMemory<byte>> HandleAsync(AskRequest request, CancellationToken cancellationToken)
        {
            seen.Add(request.Payload.ToArray());
            return inner.HandleAsync(request, cancellationToken);
        }
    }
}
