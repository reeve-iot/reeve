using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolTypeForwardHostTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static PoolTypeForwardRig RigWith(out FakePoolTypeOperation operation, string answer = "{\"done\":true}")
    {
        operation = FakePoolTypeOperation.Answering(PoolTypeForwardOperations.AlertDeliver, answer);
        return new PoolTypeForwardRig(operations: operation);
    }

    private static void EverythingRefuses(PoolTypeForwardRig rig)
    {
        rig.Replicas.Find(rig.ReplicaId).Returns((PoolReplica?)null);
        rig.Eligibility.Fence();
    }

    [Fact]
    public async Task A_request_of_another_build_is_answered_build_mismatch_before_any_other_check()
    {
        var rig = RigWith(out var operation);
        EverythingRefuses(rig);

        var reply = await rig.HandleAsync(rig.Request(operation: "unknown.operation", build: "another-build"));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardCodes.BuildMismatch);
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_operation_outside_the_table_is_refused_before_the_pool_replica_is_looked_up()
    {
        var rig = RigWith(out var operation);
        EverythingRefuses(rig);

        var reply = await rig.HandleAsync(rig.Request(operation: "unknown.operation"));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Refused);
        rig.Replicas.ReceivedCalls().Should().BeEmpty();
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task The_pool_assign_operation_is_refused_while_no_host_target_runs_it()
    {
        var rig = RigWith(out _);

        var reply = await rig.HandleAsync(rig.Request(operation: PoolTypeForwardOperations.PoolAssign));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Refused);
    }

    [Fact]
    public async Task A_pool_replica_with_no_live_session_here_is_not_host_before_the_fence_is_read()
    {
        var rig = RigWith(out var operation);
        EverythingRefuses(rig);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pool_replica_whose_session_was_lost_is_not_host()
    {
        var rig = RigWith(out _);
        rig.Replicas.Find(rig.ReplicaId).Returns(new PoolReplica(PoolTypeForwardRig.PoolId, rig.ReplicaId, 1, rig.Caller, new CancellationToken(canceled: true)));

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
    }

    [Fact]
    public async Task A_fenced_replica_answers_host_fenced_and_runs_nothing()
    {
        var rig = RigWith(out var operation);
        rig.Eligibility.Fence();

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.HostFenced);
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_admitted_request_runs_its_operation_with_the_whole_request_and_answers_ok_with_the_body()
    {
        var rig = RigWith(out var operation, "{\"outcome\":\"queued\"}");
        var request = rig.Request(body: PoolForwardRig.Json("{\"a\":[1,2]}"), deadlineMilliseconds: 12_500);

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(request));

        reply.Status.Should().Be(PoolForwardWire.Ok);
        reply.Body!.Value.GetRawText().Should().Be("{\"outcome\":\"queued\"}");
        var received = operation.Received.Should().ContainSingle().Which;
        received.PluginTypeId.Should().Be(PoolTypeForwardRig.PluginTypeId);
        received.Body.GetRawText().Should().Be("{\"a\":[1,2]}");
        received.DeadlineMilliseconds.Should().Be(12_500);
    }

    [Fact]
    public async Task A_failure_of_the_operation_is_answered_with_its_code_message_and_data()
    {
        var operation = FakePoolTypeOperation.Failing(
            PoolTypeForwardOperations.AlertDeliver,
            new PooledPluginCallException("plugin_failed", "it threw", new Dictionary<string, string> { ["k"] = "v" }));
        var rig = new PoolTypeForwardRig(operations: operation);

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request()));

        reply.Status.Should().Be(PoolForwardWire.Failed);
        reply.Code.Should().Be("plugin_failed");
        reply.Message.Should().Be("it threw");
        reply.Data.Should().BeEquivalentTo(new Dictionary<string, string> { ["k"] = "v" });
    }

    [Fact]
    public async Task An_unexpected_failure_is_answered_forward_failed_without_its_text()
    {
        var operation = FakePoolTypeOperation.Failing(PoolTypeForwardOperations.AlertDeliver, new InvalidCastException("secret detail"));
        var rig = new PoolTypeForwardRig(operations: operation);

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request()));

        reply.Status.Should().Be(PoolForwardWire.Failed);
        reply.Code.Should().Be(PoolForwardCodes.Failed);
        reply.Message.Should().NotContain("secret detail");
    }

    [Fact]
    public async Task An_operation_that_outlasts_the_deadline_the_caller_carried_is_answered_deadline_exceeded()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = new FakePoolTypeOperation(PoolTypeForwardOperations.AlertDeliver, async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return default;
        });
        var rig = new PoolTypeForwardRig(operations: operation);

        var handle = rig.HandleAsync(rig.Request(deadlineMilliseconds: 5_000));
        await started.Task.WaitAsync(Guard);
        rig.Time.Advance(TimeSpan.FromMilliseconds(5_000));

        var reply = PoolForwardRig.Answer(await handle.WaitAsync(Guard));
        reply.Status.Should().Be(PoolForwardWire.Failed);
        reply.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_cancellation_of_the_ask_reaches_the_operation_and_is_not_answered()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        var operation = new FakePoolTypeOperation(PoolTypeForwardOperations.AlertDeliver, async (_, token) =>
        {
            seen = token;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return default;
        });
        var rig = new PoolTypeForwardRig(operations: operation);
        using var cancellation = new CancellationTokenSource();

        var handle = rig.HandleAsync(rig.Request(), cancellation.Token);
        await started.Task.WaitAsync(Guard);
        await cancellation.CancelAsync();

        await handle.Awaiting(h => h.WaitAsync(Guard)).Should().ThrowAsync<OperationCanceledException>();
        seen.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task A_payload_that_does_not_read_is_answered_unreadable_and_nothing_runs()
    {
        var rig = RigWith(out var operation);

        var reply = await rig.Host.HandleAsync("{\"build\":1}", CancellationToken.None);

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Unreadable);
        operation.Received.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_request_without_a_positive_deadline_is_unreadable(long deadlineMilliseconds)
    {
        var rig = RigWith(out var operation);

        var reply = await rig.HandleAsync(rig.Request(deadlineMilliseconds: deadlineMilliseconds));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Unreadable);
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task An_answer_that_does_not_fit_the_relay_is_answered_forward_too_large()
    {
        var operation = FakePoolTypeOperation.Answering(PoolTypeForwardOperations.AlertDeliver, "\"" + new string('z', 2000) + "\"");
        var rig = new PoolTypeForwardRig(maxPayloadBytes: 700, operation);

        var reply = await rig.HandleAsync(rig.Request());

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardCodes.TooLarge);
    }

    [Fact]
    public async Task A_request_with_a_member_the_wire_does_not_know_is_unreadable()
    {
        var rig = RigWith(out var operation);
        var written = PoolTypeForwardWire.WriteRequest(rig.Request());

        var reply = await rig.Host.HandleAsync(written[..^1] + ",\"extra\":1}", CancellationToken.None);

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Unreadable);
        operation.Received.Should().BeEmpty();
    }

    [Fact]
    public void A_request_printed_names_no_body()
    {
        var rig = RigWith(out _);

        rig.Request(body: PoolForwardRig.Json("{\"password\":\"hunter2\"}")).ToString().Should().NotContain("hunter2");
    }

    [Fact]
    public void A_request_with_a_forwarder_and_a_call_round_trips_them()
    {
        var rig = RigWith(out _);
        var forwarder = new Reeve.Application.Abstractions.ReplicaProcess("sender", Guid.NewGuid());
        var callId = Guid.NewGuid();

        var read = PoolTypeForwardWire.ReadRequest(PoolTypeForwardWire.WriteRequest(rig.Request() with { Forwarder = forwarder, CallId = callId }));

        (read.Forwarder, read.CallId).Should().Be((forwarder, callId));
    }
}
