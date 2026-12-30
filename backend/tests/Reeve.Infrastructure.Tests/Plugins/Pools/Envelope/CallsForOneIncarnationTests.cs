using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Orleans;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class CallsForOneIncarnationTests : IAsyncLifetime
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly ScriptedInstanceRuntime runtime = new();
    private readonly ConcurrentQueue<Guid> reached = new();
    private readonly Guid id = Guid.NewGuid();

    private EnvelopeCluster cluster = null!;
    private IPluginInstanceGrain instance = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await EnvelopeCluster.StartAsync(
            handlers => handlers.Handle(AdapterTargets.State, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, (request, _, _) =>
            {
                reached.Enqueue(request.InstanceId);
                return Task.FromResult(new PoolEmpty());
            }),
            _ => { },
            lifecycle: new PoolLifecycle(runtime, new ScriptedInstanceSpecs(), "build-1", EnvelopeCluster.PoolId));
        instance = (await cluster.ClientAsync()).GetGrain<IPluginInstanceGrain>(id);
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task A_call_for_the_incarnation_that_runs_reaches_the_instance()
    {
        var running = await StartAsync();

        (await CallAsync(running)).Should().BeOfType<CallResult.Ok>();

        reached.Should().Equal(id);
    }

    [Fact]
    public async Task A_call_for_an_incarnation_that_a_reload_ended_is_refused_and_does_not_reach_the_instance()
    {
        var ended = await StartAsync();
        var running = await instance.Reload(Build(2)).WaitAsync(Guard);
        running.Should().BeOfType<InstanceState.Running>().Which.Incarnation.Should().NotBe(ended);

        ShouldBeRefused(await CallAsync(ended));

        reached.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_for_the_ended_incarnation_that_arrives_while_the_next_one_starts_is_refused()
    {
        var ended = await StartAsync();
        runtime.Hold("start");
        var reload = instance.Reload(Build(2));
        await runtime.Reached("start", 2).WaitAsync(Guard);

        ShouldBeRefused(await CallAsync(ended));

        runtime.Let("start");
        await reload.WaitAsync(Guard);
        reached.Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_that_names_no_incarnation_reaches_whichever_runs()
    {
        await StartAsync();
        await instance.Reload(Build(2)).WaitAsync(Guard);

        (await CallAsync(null)).Should().BeOfType<CallResult.Ok>();

        reached.Should().Equal(id);
    }

    private static InstanceBuild Build(long version) => new("fixture.plugin", "sha", null, version);

    private async Task<long> StartAsync() =>
        (await instance.Start(Build(1)).WaitAsync(Guard)).Should().BeOfType<InstanceState.Running>().Which.Incarnation;

    private Task<CallResult> CallAsync(long? incarnation) =>
        instance.Call(new PoolCall(AdapterTargets.State, Encoding.UTF8.GetBytes($$"""{"instanceId":"{{id}}"}"""), null, null, Incarnation: incarnation)).WaitAsync(Guard);

    private static void ShouldBeRefused(CallResult result) =>
        result.Should().BeOfType<CallResult.Failed>().Which.Fault.Code.Should().Be(PluginCallCodes.InstanceRestarted);
}
