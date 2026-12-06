using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Cameras;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Cameras;

public sealed class CameraHostEndpointsTests
{
    private static Task<PooledRig> RigAsync() =>
        PooledRig.StartAsync(hostSets: rig => [new CameraHostEndpoints(new HostEndpoints(rig.Bindings, rig.BackendLog), rig.Handles)]);

    private static SignalWire CandidateWire(string candidate) =>
        new(CameraSignalKindWire.Candidate, "sdp-x", candidate, "mid-x", 7, "reason-x", CameraEndReasonWire.IceFailed, "camera");

    private static Task<PoolEmpty> SignalAsync(PooledRig rig, Guid instanceId, Guid sessionId, SignalWire signal, PooledBinding? binding = null)
    {
        var request = new CameraSignalRequest(instanceId, sessionId, signal);
        return binding is null
            ? rig.FromPoolAsync(CameraHostTargets.Signal, request, PoolPluginJson.Default.CameraSignalRequest, PoolProtocolJson.Default.PoolEmpty)
            : rig.Pair.B.CallAsync(CameraHostTargets.Signal, request, PoolPluginJson.Default.CameraSignalRequest, PoolProtocolJson.Default.PoolEmpty, null, BindingMeta.Of(binding), CancellationToken.None);
    }

    private static PooledSignalSink Held(PooledRig rig, PooledBinding binding, Guid sessionId, RecordingSignalSink viewer, bool activate = true)
    {
        var sink = new PooledSignalSink(viewer, binding, rig.Time, NullLogger.Instance);
        rig.Handles.Open(binding, sessionId, sink, closeWhenIdle: false);
        if (activate)
        {
            sink.Activate();
        }

        return sink;
    }

    private static async Task<string> CodeOfAsync(Func<Task> action) => (await Assert.ThrowsAsync<PoolCallException>(action).GuardedAsync("the call to be refused")).Code;

    [Fact]
    public async Task A_signal_of_the_binding_s_session_is_offered_to_its_sink()
    {
        await using var rig = await RigAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var sessionId = Guid.NewGuid();
        var viewer = new RecordingSignalSink();
        Held(rig, instance.Binding!, sessionId, viewer);

        await SignalAsync(rig, instance.InstanceId, sessionId, CandidateWire("candidate-x")).GuardedAsync("the signal to be answered");
        await viewer.WaitForAsync(1);

        viewer.Raised.Should().Equal(new CameraSignal(CameraSignalKind.Candidate, "sdp-x", "candidate-x", "mid-x", 7, "reason-x", CameraEndReason.IceFailed) { Via = "camera" });
    }

    [Fact]
    public async Task A_signal_for_a_session_the_binding_does_not_hold_is_refused()
    {
        await using var rig = await RigAsync();
        var instance = rig.NewInstance();
        instance.Bind();

        var code = await CodeOfAsync(() => SignalAsync(rig, instance.InstanceId, Guid.NewGuid(), CandidateWire("candidate-x")));

        code.Should().Be(HandleCodes.Unknown);
    }

    [Fact]
    public async Task A_signal_of_another_instance_s_binding_cannot_reach_the_session()
    {
        await using var rig = await RigAsync();
        var owner = rig.NewInstance();
        var other = rig.NewInstance();
        owner.Bind();
        other.Bind();
        var sessionId = Guid.NewGuid();
        var viewer = new RecordingSignalSink();
        Held(rig, owner.Binding!, sessionId, viewer);

        var asOther = await CodeOfAsync(() => SignalAsync(rig, other.InstanceId, sessionId, CandidateWire("candidate-x")));
        var namingOwner = await CodeOfAsync(() => SignalAsync(rig, owner.InstanceId, sessionId, CandidateWire("candidate-x"), other.Binding));

        asOther.Should().Be(HandleCodes.Unknown);
        namingOwner.Should().Be(PluginCallCodes.InstanceUnknown);
        viewer.Raised.Should().BeEmpty();
        rig.Handles.Count<PooledSignalSink>(owner.Binding!).Should().Be(1);
    }

    [Fact]
    public async Task A_signal_of_a_type_binding_is_refused()
    {
        await using var rig = await RigAsync();
        var subject = Guid.NewGuid();
        var typeBinding = new PooledBinding(PooledBindingKind.Type, "fixture.plugin", subject, rig.ReplicaId, Substitute.For<IPluginHostServices>());
        rig.Bindings.Bind(typeBinding);
        var sessionId = Guid.NewGuid();
        var viewer = new RecordingSignalSink();
        Held(rig, typeBinding, sessionId, viewer);

        var code = await CodeOfAsync(() => SignalAsync(rig, subject, sessionId, CandidateWire("candidate-x"), typeBinding));

        code.Should().Be(HostFaultCodes.FacadeNotGranted);
        viewer.Raised.Should().BeEmpty();
    }

    [Fact]
    public async Task The_handler_answers_while_the_viewer_s_sink_is_parked()
    {
        await using var rig = await RigAsync();
        var instance = rig.NewInstance();
        instance.Bind();
        var sessionId = Guid.NewGuid();
        var viewer = new RecordingSignalSink { Park = new TaskCompletionSource() };
        Held(rig, instance.Binding!, sessionId, viewer);
        await SignalAsync(rig, instance.InstanceId, sessionId, CandidateWire("first")).GuardedAsync("the first signal to be answered");
        await viewer.WaitForAsync(1);

        await SignalAsync(rig, instance.InstanceId, sessionId, CandidateWire("second")).GuardedAsync("the second signal to be answered while the viewer is parked");
        await SignalAsync(rig, instance.InstanceId, sessionId, CandidateWire("third")).GuardedAsync("the third signal to be answered while the viewer is parked");
        viewer.Park.SetResult();
        await viewer.WaitForAsync(3);

        viewer.Raised.Select(signal => signal.Candidate).Should().Equal("first", "second", "third");
        rig.Handles.IsInUse(instance.Binding!, sessionId).Should().BeFalse();
    }
}
