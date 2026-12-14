using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RevealCallbackSenderTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Overhead = TimeSpan.FromSeconds(4);

    private readonly IReplicaRequestRelay relay = Substitute.For<IReplicaRequestRelay>();
    private readonly ReplicaProcess forwarder = new("forwarder", Guid.NewGuid());
    private readonly Guid callId = Guid.NewGuid();
    private readonly RevealCallbackSender sender;

    public RevealCallbackSenderTests()
    {
        relay.SendOverhead.Returns(Overhead);
        relay.MaxPayloadBytes.Returns(1024 * 1024);
        relay.RequestSize(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<bool>()).Returns(call => call.ArgAt<string>(1).Length);
        sender = new RevealCallbackSender(relay, forwarder, callId, NullLogger.Instance);
    }

    private void Relay(params ReplicaRelayOutcome[] outcomes)
    {
        var queue = new Queue<ReplicaRelayOutcome>(outcomes);
        relay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(queue.Dequeue()));
    }

    private static ReplicaRelayOutcome Ok(RevealCallbackAnswer answer) =>
        new ReplicaRelayOutcome.Answered(PoolCallbackWire.WriteAnswer(new PoolCallbackAnswer(PoolCallbackStatus.Ok, PoolTypeForwardWire.WriteRevealAnswer(answer))));

    private static ReplicaRelayOutcome Values(string value) => Ok(new RevealCallbackAnswer(new Dictionary<string, string> { ["Authorization"] = value }, null, null, false));

    private IEnumerable<NSubstitute.Core.ICall> Sends() =>
        relay.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync));

    [Fact]
    public async Task A_reveal_is_one_callback_to_the_forwarder_that_names_the_call_the_build_and_the_input_only()
    {
        Relay(Values("plain-value"));

        var values = await sender.RevealAsync("Headers", CancellationToken.None).WaitAsync(Guard);

        values.Should().BeEquivalentTo(new Dictionary<string, string> { ["Authorization"] = "plain-value" });
        var arguments = Sends().Single().GetArguments();
        arguments[0].Should().Be(forwarder);
        arguments[1].Should().Be(PoolCallbackWire.Kind);
        var request = PoolCallbackWire.ReadRequest((string)arguments[2]!);
        (request.Build, request.ProcessId, request.SessionId, request.Sequence).Should().Be((Reeve.PluginHost.Protocol.PoolBuild.Current, forwarder.ProcessId, callId, 1L));
        PoolTypeForwardWire.ReadRevealRequest(request.Body).Input.Should().Be("Headers");
    }

    [Fact]
    public async Task The_wait_for_the_answer_is_the_reveal_budget_plus_the_send_overhead_and_the_take_bound_is_the_smaller_of_it_and_five_seconds()
    {
        Relay(Values("a"));

        await sender.RevealAsync("Headers", CancellationToken.None).WaitAsync(Guard);

        var arguments = Sends().Single().GetArguments();
        arguments[3].Should().Be(PoolCallbackBudget.RevealAnswer(Overhead));
        arguments[4].Should().Be(PluginHolderCallBudget.TakeBound);
        ((TimeSpan)arguments[3]!).Should().BeLessThan(PoolDeadlines.Call);
    }

    [Fact]
    public async Task The_sequence_of_callbacks_of_one_execute_counts_up_from_one()
    {
        Relay(Values("a"), Values("b"));

        await sender.RevealAsync("Headers", CancellationToken.None).WaitAsync(Guard);
        await sender.RevealAsync("Other", CancellationToken.None).WaitAsync(Guard);

        Sends().Select(call => PoolCallbackWire.ReadRequest((string)call.GetArguments()[2]!).Sequence).Should().Equal(1, 2);
    }

    [Fact]
    public async Task An_input_the_forwarder_did_not_send_is_answered_with_no_values()
    {
        Relay(Ok(new RevealCallbackAnswer(null, null, null, false)));

        (await sender.RevealAsync("Other", CancellationToken.None).WaitAsync(Guard)).Should().BeNull();
    }

    [Fact]
    public async Task A_workflow_coded_fault_in_an_ok_answer_is_rebuilt_as_a_workflow_coded_exception_and_the_next_reveal_still_goes_out()
    {
        Relay(Ok(new RevealCallbackAnswer(null, "secret-unresolved", "the library refused", true)), Values("later"));

        var failure = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();
        var later = await sender.RevealAsync("Headers", CancellationToken.None).WaitAsync(Guard);

        (failure.Which.Code, failure.Which.Message).Should().Be(("secret-unresolved", "the library refused"));
        later.Should().ContainKey("Authorization");
    }

    [Fact]
    public async Task A_pool_fault_in_an_ok_answer_is_rebuilt_as_a_pool_call_exception_with_the_same_code()
    {
        Relay(Ok(new RevealCallbackAnswer(null, HostFaultCodes.ArgumentInvalid, "The input holds no map.", false)));

        var failure = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PoolCallException>();

        (failure.Which.Code, failure.Which.Message).Should().Be((HostFaultCodes.ArgumentInvalid, "The input holds no map."));
    }

    [Theory]
    [InlineData(PoolCallbackStatus.Late)]
    [InlineData(PoolCallbackStatus.Failed)]
    [InlineData(PoolCallbackStatus.UnknownSession)]
    [InlineData(PoolCallbackStatus.Fenced)]
    [InlineData(PoolCallbackStatus.BuildMismatch)]
    [InlineData(PoolCallbackStatus.OutOfOrder)]
    public async Task A_callback_answered_with_anything_but_ok_fails_this_reveal_and_every_later_one_without_sending_again(string status)
    {
        Relay(new ReplicaRelayOutcome.Answered(PoolCallbackWire.Of(status)));

        var first = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();
        var second = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();

        first.Which.Code.Should().Be(PooledBlockCodes.RevealUnavailable);
        second.Which.Code.Should().Be(PooledBlockCodes.RevealUnavailable);
        Sends().Should().ContainSingle();
    }

    [Fact]
    public async Task A_callback_the_relay_does_not_answer_fails_this_reveal_and_every_later_one_without_sending_again()
    {
        Relay(new ReplicaRelayOutcome.NoAnswer());

        await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();
        var second = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();

        second.Which.Code.Should().Be(PooledBlockCodes.RevealUnavailable);
        Sends().Should().ContainSingle();
    }

    [Fact]
    public async Task A_relay_that_does_not_take_the_callback_or_an_answer_that_does_not_read_ends_the_reveals()
    {
        Relay(new ReplicaRelayOutcome.NotTaken());
        await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();

        var garbled = new RevealCallbackSender(relay, forwarder, callId, NullLogger.Instance);
        Relay(new ReplicaRelayOutcome.Answered("not json"));
        await garbled.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();
    }

    [Fact]
    public async Task A_request_that_does_not_fit_the_relay_is_not_sent_and_ends_the_reveals()
    {
        relay.MaxPayloadBytes.Returns(10);

        var failure = await sender.RevealAsync("Headers", CancellationToken.None).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<PooledBlockCodedException>();

        failure.Which.Code.Should().Be(PooledBlockCodes.RevealUnavailable);
        Sends().Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_reveal_is_cancelled_and_not_a_reveal_failure()
    {
        using var cancellation = new CancellationTokenSource();
        relay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled<ReplicaRelayOutcome>(call.ArgAt<CancellationToken>(5)));
        await cancellation.CancelAsync();

        await sender.RevealAsync("Headers", cancellation.Token).Awaiting(r => r.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
    }
}
