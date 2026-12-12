using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins.Cluster.HolderCalls;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolForwardSenderTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly PoolForwardRig rig = new();

    private Task<JsonElement> Forward(TimeSpan? deadline = null, JsonElement? body = null, CancellationToken cancellationToken = default) =>
        rig.Sender.ForwardAsync(rig.Destination, InputTargets.Resync, body ?? PoolForwardRig.Json("{}"), deadline ?? TimeSpan.FromSeconds(30), cancellationToken);

    private void RelayAnswers(ReplicaRelayOutcome outcome) =>
        rig.SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    private void HostAnswers(string status) => RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardWire.Of(status)));

    [Fact]
    public async Task A_forward_to_a_host_that_answers_ok_returns_the_pool_answer()
    {
        rig.PoolAnswers("{\"n\":42}");

        var answer = await Forward(body: PoolForwardRig.Json("{\"q\":1}"));

        answer.GetRawText().Should().Be("{\"n\":42}");
    }

    [Fact]
    public async Task The_request_carries_the_build_the_pool_the_instance_the_incarnation_the_target_the_body_and_the_deadline()
    {
        rig.PoolAnswers("{}");

        await Forward(TimeSpan.FromSeconds(9));

        var payload = (string)rig.SenderRelay.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync)).GetArguments()[2]!;
        var request = PoolForwardWire.ReadRequest(payload);
        request.Should().BeEquivalentTo(new PoolForwardRequest(
            Reeve.PluginHost.Protocol.PoolBuild.Current, PoolForwardRig.PoolId, rig.ReplicaId.Value, rig.InstanceId, PoolForwardRig.Incarnation,
            InputTargets.Resync, PoolForwardRig.Json("{}"), 9000), options => options.Excluding(r => r.Body));
        request.Body.GetRawText().Should().Be("{}");
    }

    [Fact]
    public async Task The_answer_budget_is_the_call_deadline_plus_the_send_overhead_and_the_take_bound_is_the_smaller_of_it_and_five_seconds()
    {
        rig.PoolAnswers("{}");

        await Forward(TimeSpan.FromSeconds(30));
        await Forward(TimeSpan.FromMilliseconds(500));

        var sends = rig.SenderRelay.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync))
            .Select(call => (Answer: (TimeSpan)call.GetArguments()[3]!, Take: (TimeSpan)call.GetArguments()[4]!)).ToList();
        sends[0].Should().Be((TimeSpan.FromSeconds(34), PluginHolderCallBudget.TakeBound));
        sends[1].Should().Be((TimeSpan.FromMilliseconds(4500), TimeSpan.FromMilliseconds(4500)));
    }

    [Fact]
    public async Task The_host_replays_with_the_deadline_the_sender_passed_on()
    {
        rig.PoolAnswers("{}");

        await Forward(TimeSpan.FromSeconds(12));

        ((PoolCallOptions)rig.PoolCalls().Single().GetArguments()[4]!).Deadline.Should().Be(TimeSpan.FromSeconds(12));
    }

    [Fact]
    public async Task A_cancellation_of_the_caller_is_passed_to_the_relay_send()
    {
        using var cancellation = new CancellationTokenSource();
        rig.SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled<ReplicaRelayOutcome>(call.ArgAt<CancellationToken>(5)));
        await cancellation.CancelAsync();

        await Forward(cancellationToken: cancellation.Token).Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
        rig.SenderRelay.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync))
            .GetArguments()[5].Should().Be(cancellation.Token);
    }

    [Theory]
    [InlineData(PoolForwardCodes.Gone)]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.NotAdmitted)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    [InlineData(PoolForwardCodes.TooLarge)]
    public async Task A_host_answer_that_refuses_ends_in_a_pooled_plugin_call_exception_with_that_code(string status)
    {
        HostAnswers(status);

        var thrown = await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(status);
        thrown.Which.Message.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task A_host_answer_that_refuses_the_target_is_forward_refused_and_an_unreadable_one_is_forward_not_taken()
    {
        HostAnswers(PoolForwardWire.Refused);
        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.Refused);

        HostAnswers(PoolForwardWire.Unreadable);
        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.NotTaken);
    }

    [Fact]
    public async Task A_relay_that_finds_the_target_gone_ends_in_gone()
    {
        RelayAnswers(new ReplicaRelayOutcome.TargetGone());

        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_relay_that_did_not_take_the_request_ends_in_forward_not_taken_and_lists_what_it_covers()
    {
        RelayAnswers(new ReplicaRelayOutcome.NotTaken());

        var thrown = (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which;

        thrown.Code.Should().Be(PoolForwardCodes.NotTaken);
        thrown.Message.Should().Contain("stopping").And.Contain("another build").And.Contain("slots").And.Contain("roster");
    }

    [Fact]
    public async Task A_relay_without_an_answer_is_a_timeout_that_says_the_forward_is_unconfirmed()
    {
        RelayAnswers(new ReplicaRelayOutcome.NoAnswer());

        var thrown = await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<TimeoutException>();

        thrown.Which.Message.Should().Contain("forward unconfirmed");
    }

    [Fact]
    public async Task A_relay_failure_and_an_answer_that_does_not_read_are_forward_failed()
    {
        RelayAnswers(new ReplicaRelayOutcome.Failed());
        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.Failed);

        RelayAnswers(new ReplicaRelayOutcome.Answered("not json"));
        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.Failed);
    }

    [Fact]
    public async Task A_pool_failure_comes_back_as_the_same_code_message_and_data()
    {
        var data = new Dictionary<string, string> { ["field"] = "value", ["other"] = "x" };
        rig.PoolFails(new PoolCallException("plugin_failed", "it threw", data));

        var thrown = await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PoolCallException>();

        thrown.Which.Code.Should().Be("plugin_failed");
        thrown.Which.Message.Should().Be("it threw");
        thrown.Which.Data.Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task A_pool_failure_with_no_data_comes_back_with_none()
    {
        rig.PoolFails(new PoolCallException(PoolCallCodes.DeadlineExceeded, "The call exceeded its deadline."));

        var thrown = await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PoolCallException>();

        thrown.Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        thrown.Which.Data.Should().BeEmpty();
    }

    [Fact]
    public async Task A_request_over_the_relay_limit_is_refused_before_anything_is_sent()
    {
        var small = new PoolForwardRig(maxPayloadBytes: 400);

        var thrown = await small.Sender.ForwardAsync(small.Destination, InputTargets.Resync, PoolForwardRig.Json("\"" + new string('z', 1000) + "\""), TimeSpan.FromSeconds(1), CancellationToken.None)
            .Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(PoolForwardCodes.TooLarge);
        await small.SenderRelay.DidNotReceiveWithAnyArgs().SendWithoutRosterAsync(default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task A_request_exactly_at_the_limit_is_sent_and_one_byte_over_is_not()
    {
        var body = PoolForwardRig.Json("\"" + new string('q', 200) + "\"");
        var probe = new PoolForwardRig();
        var payload = PoolForwardWire.WriteRequest(new PoolForwardRequest(
            Reeve.PluginHost.Protocol.PoolBuild.Current, PoolForwardRig.PoolId, probe.ReplicaId.Value, probe.InstanceId, PoolForwardRig.Incarnation,
            InputTargets.Resync, body, 1000));
        var exact = probe.Envelope.SealedRequestSize(PoolForwardWire.Kind, payload, true);

        var fits = new PoolForwardRig(maxPayloadBytes: exact);
        fits.PoolAnswers("{}");
        var over = new PoolForwardRig(maxPayloadBytes: exact - 1);

        await fits.Sender.ForwardAsync(fits.Destination, InputTargets.Resync, body, TimeSpan.FromSeconds(1), CancellationToken.None);
        (await over.Sender.ForwardAsync(over.Destination, InputTargets.Resync, body, TimeSpan.FromSeconds(1), CancellationToken.None)
            .Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolForwardCodes.TooLarge);
    }

    [Fact]
    public async Task The_forward_retries_nothing_when_the_relay_does_not_take_the_request()
    {
        RelayAnswers(new ReplicaRelayOutcome.NotTaken());

        await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>();

        rig.SenderRelay.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync)).Should().Be(1);
    }

    [Fact]
    public async Task A_non_ascii_body_is_written_as_its_characters_and_costs_what_its_bytes_need()
    {
        var text = new string('\u4e2d', 1000) + "<&>'+";
        rig.PoolAnswers("{}");

        await Forward(body: PoolForwardRig.Json(JsonSerializer.Serialize(text)));

        var payload = (string)rig.SenderRelay.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync)).GetArguments()[2]!;
        payload.Should().NotContain("\\u").And.Contain(text);
        PoolForwardWire.ReadRequest(payload).Body.GetString().Should().Be(text);
        rig.Envelope.SealedRequestSize(PoolForwardWire.Kind, payload, true).Should().BeLessThan(1000 * 3 + 1024);
    }

    [Fact]
    public void A_non_ascii_answer_is_written_as_its_characters()
    {
        var text = new string('\u4e2d', 1000) + "<&>'+";

        var reply = PoolForwardWire.WriteAnswer(new PoolForwardAnswer(PoolForwardWire.Ok, PoolForwardRig.Json(JsonSerializer.Serialize(text)), null, null, null));

        reply.Should().NotContain("\\u").And.Contain(text);
        PoolForwardWire.ReadAnswer(reply).Body!.Value.GetString().Should().Be(text);
        rig.Envelope.SealedAnswerSize(reply).Should().BeLessThan(1000 * 3 + 1024);
    }

    [Fact]
    public async Task A_deadline_under_a_millisecond_is_carried_as_one_millisecond()
    {
        rig.PoolAnswers("{}");

        await Forward(TimeSpan.FromTicks(5));

        var payload = (string)rig.SenderRelay.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync)).GetArguments()[2]!;
        ((long?)PoolForwardWire.ReadRequest(payload).DeadlineMilliseconds).Should().Be(1);
    }

    [Fact]
    public async Task An_infinite_deadline_is_carried_as_absent_with_a_finite_answer_budget_and_the_host_replays_with_none()
    {
        rig.PoolAnswers("{}");

        await Forward(Timeout.InfiniteTimeSpan);

        var send = rig.SenderRelay.ReceivedCalls().Single(call => call.GetMethodInfo().Name == nameof(IReplicaRequestRelay.SendWithoutRosterAsync)).GetArguments();
        ((long?)PoolForwardWire.ReadRequest((string)send[2]!).DeadlineMilliseconds).Should().BeNull();
        ((TimeSpan)send[3]!).Should().BePositive().And.BeLessThan(TimeSpan.MaxValue);
        ((TimeSpan)send[4]!).Should().BePositive();
        ((PoolCallOptions)rig.PoolCalls().Single().GetArguments()[4]!).Deadline.Should().BeNull();
    }

    [Fact]
    public async Task A_deadline_that_is_not_positive_is_refused_at_the_sender()
    {
        await Forward(TimeSpan.Zero).Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        await rig.SenderRelay.DidNotReceiveWithAnyArgs().SendWithoutRosterAsync(default!, default!, default!, default, default, default);
    }
}
