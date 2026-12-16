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

public sealed class PoolTypeForwardSenderTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly PoolTypeForwardRig rig = new(operations: FakePoolTypeOperation.Answering(PoolTypeForwardOperations.AlertDeliver, "{\"n\":42}"));

    private Task<JsonElement> Forward(
        TimeSpan? deadline = null, JsonElement? body = null, Guid? callId = null, CancellationToken cancellationToken = default, PoolTypeForwardRig? on = null, PoolTypeForwardRun? run = null) =>
        (on ?? rig).Sender.ForwardAsync(
            (on ?? rig).Destination, PoolTypeForwardOperations.AlertDeliver, body ?? PoolForwardRig.Json("{}"), deadline ?? TimeSpan.FromSeconds(30), callId, run, cancellationToken);

    private void RelayAnswers(ReplicaRelayOutcome outcome) =>
        rig.SenderRelay.SendWithoutRosterAsync(
                Arg.Any<ReplicaProcess>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(outcome);

    private void HostAnswers(string status) => RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardWire.Of(status)));

    private async Task<PooledPluginCallException> Refused() =>
        (await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>()).Which;

    [Fact]
    public async Task A_forward_to_a_host_that_answers_ok_returns_the_operation_answer()
    {
        var answer = await Forward(body: PoolForwardRig.Json("{\"q\":1}"));

        answer.GetRawText().Should().Be("{\"n\":42}");
    }

    [Fact]
    public async Task The_request_carries_the_build_the_pool_the_replica_the_type_the_operation_the_body_and_the_deadline()
    {
        await Forward(TimeSpan.FromSeconds(9), PoolForwardRig.Json("{\"q\":1}"));

        var payload = (string)rig.Sends().Single().GetArguments()[2]!;
        var request = PoolTypeForwardWire.ReadRequest(payload);
        (request.Build, request.PoolId, request.PoolReplicaId, request.PluginTypeId, request.Operation, request.DeadlineMilliseconds).Should().Be((
            Reeve.PluginHost.Protocol.PoolBuild.Current, PoolTypeForwardRig.PoolId, rig.ReplicaId.Value, PoolTypeForwardRig.PluginTypeId,
            PoolTypeForwardOperations.AlertDeliver, 9000L));
        request.Body.GetRawText().Should().Be("{\"q\":1}");
        (request.Forwarder, request.CallId).Should().Be((null, Guid.Empty));
    }

    [Fact]
    public async Task A_call_id_makes_the_request_name_this_process_as_the_forwarder_and_the_call()
    {
        var callId = Guid.NewGuid();

        await Forward(callId: callId);

        var request = PoolTypeForwardWire.ReadRequest((string)rig.Sends().Single().GetArguments()[2]!);
        (request.Forwarder, request.CallId).Should().Be((rig.SenderRelay.Local, callId));
    }

    [Fact]
    public async Task A_run_makes_the_request_carry_its_owner_its_execution_and_its_trigger_chain()
    {
        var run = new PoolTypeForwardRun(Guid.NewGuid(), Guid.NewGuid(), [Guid.NewGuid(), Guid.NewGuid()]);

        await Forward(run: run);

        var carried = PoolTypeForwardWire.ReadRequest((string)rig.Sends().Single().GetArguments()[2]!).Run!;
        (carried.OwnerUserId, carried.ExecutionId).Should().Be((run.OwnerUserId, run.ExecutionId));
        carried.TriggerChain.Should().Equal(run.TriggerChain);
    }

    [Fact]
    public async Task A_forward_without_a_run_carries_none()
    {
        await Forward();

        PoolTypeForwardWire.ReadRequest((string)rig.Sends().Single().GetArguments()[2]!).Run.Should().BeNull();
    }

    [Fact]
    public async Task The_request_is_addressed_to_the_host_process_of_the_destination_in_the_type_forward_kind()
    {
        await Forward();

        var arguments = rig.Sends().Single().GetArguments();
        arguments[0].Should().Be(rig.Destination.Host);
        arguments[1].Should().Be(PoolTypeForwardWire.Kind);
    }

    [Fact]
    public async Task The_answer_budget_is_the_call_deadline_plus_the_send_overhead_and_the_take_bound_is_the_smaller_of_it_and_five_seconds()
    {
        await Forward(TimeSpan.FromSeconds(30));
        await Forward(TimeSpan.FromMilliseconds(500));

        var sends = rig.Sends().Select(call => (Answer: (TimeSpan)call.GetArguments()[3]!, Take: (TimeSpan)call.GetArguments()[4]!)).ToList();
        sends[0].Should().Be((TimeSpan.FromSeconds(34), PluginHolderCallBudget.TakeBound));
        sends[1].Should().Be((TimeSpan.FromMilliseconds(4500), TimeSpan.FromMilliseconds(4500)));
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
        rig.Sends().Single().GetArguments()[5].Should().Be(cancellation.Token);
    }

    [Fact]
    public async Task A_deadline_that_is_not_positive_is_refused_before_anything_is_sent()
    {
        await Forward(TimeSpan.Zero).Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<ArgumentOutOfRangeException>();

        rig.Sends().Should().BeEmpty();
    }

    [Theory]
    [InlineData(PoolForwardCodes.NotHost)]
    [InlineData(PoolForwardCodes.HostFenced)]
    [InlineData(PoolForwardCodes.BuildMismatch)]
    public async Task A_host_answer_that_refuses_ends_in_a_pooled_plugin_call_exception_with_that_code_that_says_nothing_ran(string status)
    {
        HostAnswers(status);

        var thrown = await Refused();

        thrown.Code.Should().Be(status);
        thrown.Message.Should().Contain(PoolTypeForwardRig.PoolId).And.Contain("Nothing ran");
    }

    [Fact]
    public async Task A_host_answer_that_refuses_the_operation_is_forward_refused_and_an_unreadable_one_is_forward_not_taken()
    {
        HostAnswers(PoolForwardWire.Refused);
        (await Refused()).Code.Should().Be(PoolForwardCodes.Refused);

        HostAnswers(PoolForwardWire.Unreadable);
        (await Refused()).Code.Should().Be(PoolForwardCodes.NotTaken);
    }

    [Fact]
    public async Task A_relay_that_finds_the_target_gone_ends_as_no_longer_the_host()
    {
        RelayAnswers(new ReplicaRelayOutcome.TargetGone());

        (await Refused()).Code.Should().Be(PoolForwardCodes.NotHost);
    }

    [Fact]
    public async Task A_relay_that_did_not_take_the_request_ends_in_forward_not_taken_and_names_no_instance()
    {
        RelayAnswers(new ReplicaRelayOutcome.NotTaken());

        var thrown = await Refused();

        thrown.Code.Should().Be(PoolForwardCodes.NotTaken);
        thrown.Message.Should().Contain("nothing ran").And.NotContain("instance");
        rig.Sends().Should().ContainSingle();
    }

    [Fact]
    public async Task A_relay_without_an_answer_is_a_timeout_that_says_the_forward_is_unconfirmed()
    {
        RelayAnswers(new ReplicaRelayOutcome.NoAnswer());

        var thrown = await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<TimeoutException>();

        thrown.Which.Message.Should().Contain("forward unconfirmed").And.Contain("may have run");
    }

    [Fact]
    public async Task A_relay_failure_and_an_answer_that_does_not_read_are_forward_failed_and_may_have_run()
    {
        RelayAnswers(new ReplicaRelayOutcome.Failed());
        var failed = await Refused();
        failed.Code.Should().Be(PoolForwardCodes.Failed);
        failed.Message.Should().Contain("may have run");

        RelayAnswers(new ReplicaRelayOutcome.Answered("not json"));
        (await Refused()).Code.Should().Be(PoolForwardCodes.Failed);
    }

    [Fact]
    public async Task A_failure_the_host_answers_comes_back_as_a_pooled_plugin_call_exception_with_the_same_code_message_and_data()
    {
        var data = new Dictionary<string, string> { ["field"] = "value" };
        RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardAnswers.Failed(new PoolCallException("block_failed", "it threw", data))));

        var thrown = await Refused();

        thrown.Code.Should().Be("block_failed");
        thrown.Message.Should().Be("it threw");
        thrown.Data.Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task A_deadline_failure_the_host_answers_is_a_timeout_and_a_lost_pool_is_a_pool_not_running_failure()
    {
        RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardAnswers.Failed(new PoolCallException(PoolCallCodes.DeadlineExceeded, "late"))));
        await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<TimeoutException>();

        RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardAnswers.Failed(new PoolCallException(PoolCallCodes.SessionEnded, "gone"))));
        (await Refused()).Code.Should().Be(PoolCallCodes.SessionEnded);

        RelayAnswers(new ReplicaRelayOutcome.Answered(PoolForwardAnswers.Failed(new PoolCallException(PluginCallCodes.PluginNotSupported, "no"))));
        await Forward().Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task A_request_over_the_relay_limit_is_refused_before_anything_is_sent_and_says_the_request_was_too_large()
    {
        var small = new PoolTypeForwardRig(maxPayloadBytes: 400);

        var thrown = await Forward(body: PoolForwardRig.Json("\"" + new string('z', 1000) + "\""), on: small)
            .Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>();

        thrown.Which.Code.Should().Be(PoolTypeForwardCodes.RequestTooLarge);
        thrown.Which.Message.Should().Contain("relay").And.Contain("request");
        small.Sends().Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_the_host_found_too_large_says_the_response_was_too_large()
    {
        HostAnswers(PoolForwardCodes.TooLarge);

        var thrown = await Refused();

        thrown.Code.Should().Be(PoolTypeForwardCodes.ResponseTooLarge);
        thrown.Message.Should().Contain("relay").And.Contain("response");
    }

    [Fact]
    public async Task A_request_exactly_at_the_limit_is_sent_and_one_byte_over_is_not()
    {
        var body = PoolForwardRig.Json("\"" + new string('q', 200) + "\"");
        var probe = new PoolTypeForwardRig();
        var payload = PoolTypeForwardWire.WriteRequest(new PoolTypeForwardRequest(
            Reeve.PluginHost.Protocol.PoolBuild.Current, PoolTypeForwardRig.PoolId, probe.ReplicaId.Value, PoolTypeForwardRig.PluginTypeId,
            PoolTypeForwardOperations.AlertDeliver, body, 1000));
        var exact = probe.Envelope.SealedRequestSize(PoolTypeForwardWire.Kind, payload, true);

        var fits = new PoolTypeForwardRig(exact, FakePoolTypeOperation.Answering(PoolTypeForwardOperations.AlertDeliver, "{}"));
        var over = new PoolTypeForwardRig(exact - 1);

        await Forward(TimeSpan.FromSeconds(1), body, on: fits);
        (await Forward(TimeSpan.FromSeconds(1), body, on: over).Awaiting(f => f.WaitAsync(Guard)).Should().ThrowAsync<PooledPluginCallException>())
            .Which.Code.Should().Be(PoolTypeForwardCodes.RequestTooLarge);
    }

    [Fact]
    public async Task A_non_ascii_body_is_written_as_its_characters()
    {
        var text = new string('中', 1000) + "<&>'+";

        await Forward(body: PoolForwardRig.Json(JsonSerializer.Serialize(text)));

        var payload = (string)rig.Sends().Single().GetArguments()[2]!;
        payload.Should().NotContain("\\u").And.Contain(text);
        PoolTypeForwardWire.ReadRequest(payload).Body.GetString().Should().Be(text);
    }

    [Fact]
    public async Task Nothing_is_retried_when_the_relay_does_not_take_the_request()
    {
        RelayAnswers(new ReplicaRelayOutcome.NotTaken());

        await Refused();

        rig.Sends().Should().ContainSingle();
    }
}
