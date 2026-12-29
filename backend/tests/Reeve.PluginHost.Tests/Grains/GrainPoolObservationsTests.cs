using System.Reflection;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Orleans.Runtime.Messaging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Session;
using Reeve.PluginHost.Tests.Cluster;
using Xunit;

namespace Reeve.PluginHost.Tests.Grains;

public sealed class GrainPoolObservationsTests
{
    [Fact]
    public async Task The_observation_of_the_supervisor_is_returned()
    {
        var expected = ScriptedObservations.Of([ScriptedObservations.Running(Guid.NewGuid(), "pool-fixture")]);

        var observed = await ObserveAsync(new ScriptedSupervisor(() => Task.FromResult(expected)));

        observed.Should().BeSameAs(expected);
    }

    [Fact]
    public async Task A_gateway_too_busy_to_take_the_call_answers_session_ended()
    {
        var observe = () => ObserveAsync(new ScriptedSupervisor(() => throw new GatewayTooBusyException()));

        (await observe.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_supervisor_that_times_out_answers_deadline_exceeded()
    {
        var observe = () => ObserveAsync(new ScriptedSupervisor(() => throw new TimeoutException("no response")));

        (await observe.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_supervisor_that_does_not_answer_within_the_bound_answers_deadline_exceeded()
    {
        var time = new FakeTimeProvider();
        var supervisor = new ScriptedSupervisor(() => Task.Delay(Timeout.InfiniteTimeSpan).ContinueWith<PoolObserved>(_ => throw new InvalidOperationException(), TaskScheduler.Default));

        var observing = ObserveAsync(supervisor, time);
        time.Advance(GrainPoolObservations.Bound);

        (await Assert.ThrowsAsync<PoolCallException>(() => observing.WaitAsync(TimeSpan.FromSeconds(60)))).Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    private static Task<PoolObserved> ObserveAsync(ScriptedSupervisor supervisor, TimeProvider? clock = null)
    {
        var factory = DispatchProxy.Create<IGrainFactory, SupervisorGrainFactory>();
        ((SupervisorGrainFactory)factory).Grain = supervisor;
        return new GrainPoolObservations(factory, "pool-wide", clock ?? TimeProvider.System).ObserveAsync(CancellationToken.None);
    }

    public class SupervisorGrainFactory : DispatchProxy
    {
        internal ScriptedSupervisor Grain { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod is { Name: "GetGrain", IsGenericMethod: true } && targetMethod.GetGenericArguments() is [var type] && type == typeof(IPoolSupervisorGrain)
                ? Grain
                : throw new NotSupportedException($"The grain factory double does not answer {targetMethod?.Name}.");
    }

    internal sealed class ScriptedSupervisor(Func<Task<PoolObserved>> observe) : IPoolSupervisorGrain
    {
        public Task<PoolObserved> Observe() => observe();

        public Task<PoolObserved> Ensure(DesiredInstances desired) => throw new NotSupportedException();

        public Task<PoolObserved> Sweep() => throw new NotSupportedException();

        public Task ReleaseType(string pluginTypeId) => throw new NotSupportedException();

        public Task<OperatorAnswer> Operate(Guid instanceId, InstanceOperation operation) => throw new NotSupportedException();

        public Task Ended(Guid instanceId, long incarnation, Fault fault) => throw new NotSupportedException();

        public Task<CallResult> Describe(TypeDescribe request) => throw new NotSupportedException();

        public Task<SpreadAnswer> Spread() => throw new NotSupportedException();
    }
}
