using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Orleans;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.PluginHost.Tests.Grains;

public sealed class GrainInstanceCallsTests
{
    private static readonly Guid Instance = Guid.NewGuid();

    [Fact]
    public async Task A_gateway_too_busy_to_take_the_call_answers_session_ended()
    {
        var grain = new ScriptedGrain(_ => throw new GatewayTooBusyException());

        var call = () => CallAsync(grain);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task An_unreachable_result_answers_session_ended()
    {
        var grain = new ScriptedGrain(_ => Task.FromResult<CallResult>(new CallResult.Unreachable()));

        var call = () => CallAsync(grain);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PoolCallCodes.SessionEnded);
    }

    [Fact]
    public async Task A_silo_that_vanishes_during_the_call_answers_deadline_exceeded_and_says_the_effect_is_not_known()
    {
        var grain = new ScriptedGrain(_ => throw new SiloUnavailableException("gone"));

        var call = () => CallAsync(grain);

        var failure = (await call.Should().ThrowAsync<PoolCallException>()).Which;
        failure.Code.Should().Be(PoolCallCodes.DeadlineExceeded);
        failure.Message.Should().Contain("whether it took effect is not known");
    }

    [Fact]
    public async Task A_call_not_answered_within_its_deadline_answers_deadline_exceeded()
    {
        var time = new FakeTimeProvider();
        var grain = new ScriptedGrain(async token =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new CallResult.Unreachable();
        });

        var call = CallAsync(grain, TimeSpan.FromSeconds(5), time);
        await grain.Arrived;
        time.Advance(TimeSpan.FromSeconds(5));

        (await Assert.ThrowsAsync<PoolCallException>(() => call)).Code.Should().Be(PoolCallCodes.DeadlineExceeded);
    }

    [Fact]
    public async Task A_refusal_of_the_instance_keeps_its_code()
    {
        var grain = new ScriptedGrain(_ => Task.FromResult<CallResult>(new CallResult.Failed(new Fault(PluginCallCodes.FlowUnknown, "No such flow.", new Dictionary<string, string>()))));

        var call = () => CallAsync(grain);

        (await call.Should().ThrowAsync<PoolCallException>()).Which.Code.Should().Be(PluginCallCodes.FlowUnknown);
    }

    [Fact]
    public async Task An_answer_of_the_instance_is_read_as_the_response()
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new InstanceRepairStartAnswer(null), PoolPluginJson.Default.InstanceRepairStartAnswer);
        var grain = new ScriptedGrain(_ => Task.FromResult<CallResult>(new CallResult.Ok(payload)));

        var answer = await CallAsync(grain);

        answer.Answer.Should().BeNull();
    }

    private static Task<InstanceRepairStartAnswer> CallAsync(ScriptedGrain grain, TimeSpan? deadline = null, TimeProvider? clock = null)
    {
        var factory = DispatchProxy.Create<IGrainFactory, GrainFactoryProxy>();
        ((GrainFactoryProxy)factory).Grain = grain;
        var calls = new GrainInstanceCalls(factory, clock ?? TimeProvider.System);
        var json = PoolPluginJson.Default;
        return calls.CallAsync(
            Instance,
            FlowTargets.InstanceRepairStart,
            new InstanceRepairStartRequest(Instance, "pool-fixture", new RepairStartRequest("flow")),
            json.InstanceRepairStartRequest,
            json.InstanceRepairStartAnswer,
            deadline,
            CancellationToken.None);
    }
}

public class GrainFactoryProxy : DispatchProxy
{
    public IPluginInstanceGrain Grain { get; set; } = null!;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod is { Name: "GetGrain", IsGenericMethod: true } && targetMethod.GetGenericArguments() is [var type] && type == typeof(IPluginInstanceGrain)
            ? Grain
            : throw new NotSupportedException($"The grain factory double does not answer {targetMethod?.Name}.");
}

internal sealed class ScriptedGrain(Func<CancellationToken, Task<CallResult>> call) : IPluginInstanceGrain
{
    private readonly TaskCompletionSource arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Arrived => arrived.Task;

    public Task<CallResult> Call(PoolCall poolCall, CancellationToken cancellationToken = default)
    {
        arrived.TrySetResult();
        return call(cancellationToken);
    }

    public Task<InstanceState> Start(InstanceBuild build, long generation) => throw new NotSupportedException();

    public Task<InstanceState> Stop() => throw new NotSupportedException();

    public Task<InstanceState> Reload(InstanceBuild build, long generation) => throw new NotSupportedException();

    public Task<InstanceHealth> Health() => throw new NotSupportedException();

    public Task Feed(FeedDelivery delivery) => throw new NotSupportedException();
}
