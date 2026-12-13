using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PoolForwardHostTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private readonly PoolForwardRig rig = new();

    private void EverythingRefuses()
    {
        rig.Replicas.Find(rig.ReplicaId).Returns((Reeve.Infrastructure.Plugins.Pools.PoolReplica?)null);
        rig.Eligibility.Fence();
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns((PluginIncarnation?)null);
        rig.Plugins.GetPlugin(rig.InstanceId).Returns((IReevePlugin?)null);
    }

    [Fact]
    public async Task A_request_of_another_build_is_answered_build_mismatch_before_any_other_check()
    {
        EverythingRefuses();

        var reply = await rig.HandleAsync(rig.Request(target: "plugin.adapter.state", build: "another-build"));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardCodes.BuildMismatch);
    }

    [Fact]
    public async Task A_target_outside_the_table_is_refused_before_any_state_is_read()
    {
        EverythingRefuses();

        var reply = await rig.HandleAsync(rig.Request(target: AdapterTargets.Observe));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Refused);
        rig.Replicas.ReceivedCalls().Should().BeEmpty();
        rig.Plugins.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(LifecycleTargets.Create)]
    [InlineData(LifecycleTargets.Start)]
    [InlineData(LifecycleTargets.Stop)]
    [InlineData(LifecycleTargets.Dispose)]
    [InlineData(LifecycleTargets.Describe)]
    [InlineData(LifecycleTargets.Health)]
    [InlineData(AdapterTargets.Observe)]
    [InlineData(AdapterTargets.Gap)]
    [InlineData(AdapterTargets.CheckpointCreate)]
    [InlineData(DrainTargets.Capture)]
    public async Task A_lifecycle_adapter_observation_checkpoint_or_drain_target_is_refused(string target)
    {
        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: target))).Status.Should().Be(PoolForwardWire.Refused);
    }

    [Theory]
    [InlineData(AdapterTargets.Discovered)]
    [InlineData(AdapterTargets.State)]
    [InlineData(AdapterTargets.DataFrame)]
    public async Task An_adapter_telemetry_or_data_frame_target_is_admitted_and_runs_in_the_pool(string target)
    {
        rig.PoolAnswers("{}");

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: target))).Status.Should().Be(PoolForwardWire.Ok);

        rig.PoolCalls().Single().GetArguments()[0].Should().Be(target);
    }

    [Fact]
    public async Task A_pool_replica_with_no_live_session_here_is_not_host_before_the_fence_is_read()
    {
        EverythingRefuses();
        rig.Replicas.Find(rig.ReplicaId).Returns((Reeve.Infrastructure.Plugins.Pools.PoolReplica?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
    }

    [Fact]
    public async Task A_pool_replica_whose_session_was_lost_is_not_host()
    {
        rig.Replicas.Find(rig.ReplicaId).Returns(new Reeve.Infrastructure.Plugins.Pools.PoolReplica(
            PoolForwardRig.PoolId, rig.ReplicaId, 1, rig.Caller, new CancellationToken(canceled: true)));

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
    }

    [Fact]
    public async Task A_fenced_replica_answers_host_fenced_before_it_looks_for_the_instance()
    {
        rig.Eligibility.Fence();
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns((PluginIncarnation?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.HostFenced);
        rig.Plugins.DidNotReceiveWithAnyArgs().GetPluginIncarnation(default);
    }

    [Fact]
    public async Task An_instance_that_does_not_run_here_is_gone_before_admission_is_read()
    {
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns((PluginIncarnation?)null);
        rig.Plugins.GetPlugin(rig.InstanceId).Returns((IReevePlugin?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task An_instance_of_another_incarnation_is_gone()
    {
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns(new PluginIncarnation(rig.Plugin, PoolForwardRig.Incarnation + 1));

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_running_instance_the_host_does_not_admit_is_not_admitted()
    {
        rig.Plugins.GetPlugin(rig.InstanceId).Returns((IReevePlugin?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotAdmitted);
        rig.Caller.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task The_http_endpoint_target_needs_the_endpoint_grant_and_other_targets_do_not()
    {
        rig.Plugins.IsPermissionGranted(rig.InstanceId, Arg.Any<string>()).Returns(false);
        rig.PoolAnswers("{}");

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: EndpointTargets.Handle))).Status.Should().Be(PoolForwardCodes.NotAdmitted);
        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: InputTargets.Resync))).Status.Should().Be(PoolForwardWire.Ok);

        rig.Plugins.IsPermissionGranted(rig.InstanceId, Arg.Any<string>()).Returns(true);
        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: EndpointTargets.Handle))).Status.Should().Be(PoolForwardWire.Ok);
    }

    [Fact]
    public async Task An_admitted_instance_is_replayed_to_the_pool_with_its_owner_the_body_and_the_remaining_deadline()
    {
        rig.PoolAnswers("{\"done\":true}");

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(
            target: ViewTargets.Build, body: PoolForwardRig.Json("{\"a\":[1,2]}"), deadlineMilliseconds: 12_500)));

        reply.Status.Should().Be(PoolForwardWire.Ok);
        reply.Body!.Value.GetRawText().Should().Be("{\"done\":true}");
        var call = rig.PoolCalls().Single();
        var arguments = call.GetArguments();
        arguments[0].Should().Be(ViewTargets.Build);
        ((JsonElement)arguments[1]!).GetRawText().Should().Be("{\"a\":[1,2]}");
        var options = (PoolCallOptions)arguments[4]!;
        options.Deadline.Should().Be(TimeSpan.FromMilliseconds(12_500));
        options.Owner.Should().Be(PoolOwners.Instance(rig.InstanceId));
        options.Class.Should().Be(PoolCallClass.Normal);
    }

    [Fact]
    public async Task A_pool_failure_is_answered_with_its_code_message_and_data()
    {
        rig.PoolFails(new PoolCallException("plugin_failed", "it threw", new Dictionary<string, string> { ["k"] = "v" }));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request()));

        reply.Status.Should().Be(PoolForwardWire.Failed);
        reply.Code.Should().Be("plugin_failed");
        reply.Message.Should().Be("it threw");
        reply.Data.Should().BeEquivalentTo(new Dictionary<string, string> { ["k"] = "v" });
    }

    [Fact]
    public async Task A_cancellation_of_the_ask_reaches_the_pool_call()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        rig.Caller.CallAsync(
                Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<JsonElement>>(),
                Arg.Any<System.Text.Json.Serialization.Metadata.JsonTypeInfo<JsonElement>>(), Arg.Any<PoolCallOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                seen = call.ArgAt<CancellationToken>(5);
                started.SetResult();
                return Task.Delay(Timeout.Infinite, seen).ContinueWith<JsonElement>(_ => default, TaskContinuationOptions.NotOnCanceled);
            });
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
        var reply = await rig.Host.HandleAsync("{\"build\":1}", CancellationToken.None);

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Unreadable);
        rig.Caller.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task A_deadline_that_is_not_positive_is_unreadable(long milliseconds)
    {
        var reply = await rig.HandleAsync(rig.Request(deadlineMilliseconds: milliseconds));

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardWire.Unreadable);
    }

    [Fact]
    public async Task An_answer_that_does_not_fit_the_relay_is_answered_forward_too_large()
    {
        var small = new PoolForwardRig(maxPayloadBytes: 600);
        small.PoolAnswers("\"" + new string('x', 2000) + "\"");

        var reply = await small.HandleAsync(small.Request());

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardCodes.TooLarge);
    }

    [Fact]
    public async Task An_answer_exactly_at_the_limit_is_carried_and_one_byte_over_is_not()
    {
        var probe = new PoolForwardRig();
        var body = "\"" + new string('y', 300) + "\"";
        var answer = PoolForwardWire.WriteAnswer(new PoolForwardAnswer(PoolForwardWire.Ok, PoolForwardRig.Json(body), null, null, null));
        var exact = probe.Envelope.SealedAnswerSize(answer);

        var fits = new PoolForwardRig(maxPayloadBytes: exact);
        fits.PoolAnswers(body);
        var over = new PoolForwardRig(maxPayloadBytes: exact - 1);
        over.PoolAnswers(body);

        PoolForwardRig.Answer(await fits.HandleAsync(fits.Request())).Status.Should().Be(PoolForwardWire.Ok);
        PoolForwardRig.Answer(await over.HandleAsync(over.Request())).Status.Should().Be(PoolForwardCodes.TooLarge);
    }

    [Fact]
    public async Task A_json_null_answer_from_the_pool_is_a_malformed_response_as_it_is_locally()
    {
        rig.PoolAnswers("null");

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request()));

        reply.Status.Should().Be(PoolForwardWire.Failed);
        reply.Code.Should().Be(PoolCallCodes.MalformedResponse);
        reply.Message.Should().Be("The response payload is empty.");
    }

    [Fact]
    public async Task A_failure_answer_that_does_not_fit_the_relay_is_answered_forward_too_large()
    {
        var small = new PoolForwardRig(maxPayloadBytes: 600);
        small.PoolFails(new PoolCallException("plugin_failed", "it threw", Enumerable.Range(0, 200).ToDictionary(i => "key" + i, i => new string('v', 40))));

        var reply = await small.HandleAsync(small.Request());

        PoolForwardRig.Answer(reply).Status.Should().Be(PoolForwardCodes.TooLarge);
    }

    [Fact]
    public async Task An_instance_bound_to_another_pool_replica_than_the_request_names_is_answered_not_host_and_no_call_is_made()
    {
        rig.Plugin.BoundReplica.Returns(Reeve.Infrastructure.Plugins.Pools.PoolReplicaId.New());

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
        rig.Caller.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_that_is_not_pooled_is_answered_not_host()
    {
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns(new PluginIncarnation(Substitute.For<IReevePlugin>(), PoolForwardRig.Incarnation));

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
    }

    [Fact]
    public async Task The_binding_is_read_after_the_instance_is_found_and_before_admission()
    {
        rig.Plugin.BoundReplica.Returns(Reeve.Infrastructure.Plugins.Pools.PoolReplicaId.New());
        rig.Plugins.GetPlugin(rig.InstanceId).Returns((IReevePlugin?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.NotHost);
        rig.Plugins.GetPluginIncarnation(rig.InstanceId).Returns((PluginIncarnation?)null);
        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request())).Status.Should().Be(PoolForwardCodes.Gone);
    }

    [Fact]
    public async Task A_target_the_host_runs_itself_is_not_replayed_to_the_pool_and_its_body_is_the_answer()
    {
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(PoolForwardRig.Json("{\"opened\":true}")));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open)));

        reply.Status.Should().Be(PoolForwardWire.Ok);
        reply.Body!.Value.GetRawText().Should().Be("{\"opened\":true}");
        rig.Caller.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_side_target_is_run_only_after_the_placement_checks_of_every_other_target()
    {
        rig.Plugins.GetPlugin(rig.InstanceId).Returns((IReevePlugin?)null);

        PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open))).Status.Should().Be(PoolForwardCodes.NotAdmitted);

        await rig.HostTargets.DidNotReceiveWithAnyArgs().RunAsync(default!, default);
    }

    [Fact]
    public async Task The_negotiation_read_of_a_camera_is_still_replayed_to_the_pool()
    {
        rig.PoolAnswers("{\"value\":true}");

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.CanNegotiate)));

        reply.Status.Should().Be(PoolForwardWire.Ok);
        rig.PoolCalls().Single().GetArguments()[0].Should().Be(CameraTargets.CanNegotiate);
    }

    [Fact]
    public async Task A_pooled_plugin_failure_of_a_host_side_target_is_answered_with_its_code_message_and_data()
    {
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonElement>(new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(
                "plugin_failed", "it threw", new Dictionary<string, string> { ["k"] = "v" })));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open)));

        (reply.Status, reply.Code, reply.Message).Should().Be((PoolForwardWire.Failed, "plugin_failed", "it threw"));
        reply.Data.Should().BeEquivalentTo(new Dictionary<string, string> { ["k"] = "v" });
    }

    [Theory]
    [InlineData(typeof(TimeoutException), PoolCallCodes.DeadlineExceeded)]
    [InlineData(typeof(NotSupportedException), PluginCallCodes.PluginNotSupported)]
    [InlineData(typeof(Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException), PoolCallCodes.SessionEnded)]
    public async Task A_mapped_exception_of_a_host_side_target_is_answered_with_the_code_the_sender_maps_back_to_it(Type exception, string code)
    {
        var thrown = exception == typeof(Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException)
            ? new Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPluginCallException(PoolCallCodes.SessionEnded, "the pool is not running")
            : (Exception)Activator.CreateInstance(exception, "it said so")!;
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<JsonElement>(thrown));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open)));

        (reply.Status, reply.Code, reply.Message).Should().Be((PoolForwardWire.Failed, code, thrown.Message));
    }

    [Fact]
    public async Task Any_other_exception_of_a_host_side_target_is_answered_forward_failed_with_a_plain_text_that_does_not_repeat_its_message()
    {
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<JsonElement>(new InvalidOperationException("secret-token-123")));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open)));

        (reply.Status, reply.Code).Should().Be((PoolForwardWire.Failed, PoolForwardCodes.Failed));
        reply.Message.Should().NotBeNullOrWhiteSpace().And.NotContain("secret-token-123");
    }

    [Fact]
    public async Task An_exception_that_is_not_a_pool_call_failure_of_a_pool_replayed_target_is_answered_forward_failed_too()
    {
        rig.PoolFails(new InvalidOperationException("secret-token-123"));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request()));

        (reply.Status, reply.Code).Should().Be((PoolForwardWire.Failed, PoolForwardCodes.Failed));
        reply.Message.Should().NotContain("secret-token-123");
    }

    [Fact]
    public async Task A_body_a_host_side_target_cannot_read_is_answered_as_a_malformed_request()
    {
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<JsonElement>(new JsonException("no")));

        var reply = PoolForwardRig.Answer(await rig.HandleAsync(rig.Request(target: CameraTargets.Open)));

        (reply.Status, reply.Code).Should().Be((PoolForwardWire.Failed, PoolCallCodes.MalformedRequest));
    }

    [Fact]
    public async Task A_cancellation_of_the_ask_is_not_answered_when_a_host_side_target_ends_with_it()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<JsonElement>(new OperationCanceledException(cancellation.Token)));

        var handle = () => rig.HandleAsync(rig.Request(target: CameraTargets.Open), cancellation.Token);

        await handle.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Each_registered_set_of_host_side_targets_answers_its_own_targets_by_name()
    {
        var opens = Substitute.For<IForwardHostTargets>();
        opens.Targets.Returns([CameraTargets.Open]);
        var closes = Substitute.For<IForwardHostTargets>();
        closes.Targets.Returns([CameraTargets.Close]);
        closes.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(PoolForwardRig.Json("{\"closed\":true}")));
        var host = rig.HostOver(opens, closes);

        var reply = PoolForwardRig.Answer(await host.HandleAsync(PoolForwardWire.WriteRequest(rig.Request(target: CameraTargets.Close)), CancellationToken.None));

        reply.Body!.Value.GetRawText().Should().Be("{\"closed\":true}");
        await opens.DidNotReceiveWithAnyArgs().RunAsync(default!, default);
    }

    [Fact]
    public void A_target_name_that_two_registered_sets_answer_is_refused_when_the_host_is_built_and_names_the_target()
    {
        var first = Substitute.For<IForwardHostTargets>();
        first.Targets.Returns([CameraTargets.Open, CameraTargets.Send]);
        var second = Substitute.For<IForwardHostTargets>();
        second.Targets.Returns([CameraTargets.Send]);

        var build = () => rig.HostOver(first, second);

        build.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(CameraTargets.Send);
    }

    [Fact]
    public async Task A_host_side_target_that_outlasts_the_carried_deadline_is_cancelled_and_answered_deadline_exceeded()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken seen = default;
        rig.HostTargets.RunAsync(Arg.Any<PoolForwardRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            seen = call.ArgAt<CancellationToken>(1);
            started.SetResult();
            return Task.Delay(Timeout.Infinite, seen).ContinueWith(_ => PoolForwardRig.Json("{}"), TaskContinuationOptions.NotOnCanceled);
        });

        var handling = rig.HandleAsync(rig.Request(target: CameraTargets.Open, deadlineMilliseconds: 5_000));
        await started.Task.WaitAsync(Guard);
        seen.IsCancellationRequested.Should().BeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(4_999));
        seen.IsCancellationRequested.Should().BeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        var reply = PoolForwardRig.Answer(await handling.WaitAsync(Guard));

        (reply.Status, reply.Code).Should().Be((PoolForwardWire.Failed, PoolCallCodes.DeadlineExceeded));
        seen.IsCancellationRequested.Should().BeTrue();
    }
}
