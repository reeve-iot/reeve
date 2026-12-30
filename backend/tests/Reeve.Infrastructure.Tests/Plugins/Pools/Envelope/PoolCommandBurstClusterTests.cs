using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Envelope;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Messages;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

public sealed class PoolCommandBurstClusterTests : IAsyncLifetime
{
    private const string Held = "test.command.held";
    private const string Quick = "test.command.quick";

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim entered = new(0);
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private EnvelopeCluster cluster = null!;

    public async ValueTask InitializeAsync() => cluster = await EnvelopeCluster.StartAsync(RegisterCommands, _ => { });

    public async ValueTask DisposeAsync()
    {
        release.TrySetResult();
        await cluster.DisposeAsync();
        entered.Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_burst_of_commands_far_above_the_places_of_a_pool_process_waits_and_every_command_is_done(int backendReplicas)
    {
        const int CommandsPerReplica = 200;
        var instances = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();
        var callers = await CallersAsync(backendReplicas);

        var commands = callers
            .SelectMany(caller => Enumerable.Range(0, CommandsPerReplica).Select(index => Send(caller, Held, instances[index % instances.Count])))
            .ToList();
        await EnteredAsync(backendReplicas * PoolCallLimits.MaxOutstanding);
        await Task.WhenAll(callers.Select(caller => Send(caller, Quick, Guid.NewGuid(), PoolCallClass.Urgent))).WaitAsync(Guard);
        commands.Should().OnlyContain(command => !command.IsCompleted);
        release.SetResult();

        var answers = await Task.WhenAll(commands).WaitAsync(Guard);
        answers.Should().HaveCount(backendReplicas * CommandsPerReplica);
    }

    [Fact]
    public async Task A_plugin_that_does_not_answer_its_commands_leaves_the_commands_of_the_other_plugins_untouched()
    {
        var stuck = Guid.NewGuid();
        var others = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();
        var callers = await CallersAsync(2);
        var waiting = callers
            .SelectMany(caller => Enumerable.Range(0, 100).Select(_ => Send(caller, Held, stuck)))
            .ToList();
        await EnteredAsync(callers.Count * PoolCallLimits.MaxOutstandingPerOwner);

        var answers = await Task.WhenAll(callers.SelectMany(caller => Enumerable.Range(0, 200).Select(index => Send(caller, Quick, others[index % others.Count])))).WaitAsync(Guard);

        answers.Should().HaveCount(400);
        waiting.Should().OnlyContain(command => !command.IsCompleted);
        release.SetResult();
        (await Task.WhenAll(waiting).WaitAsync(Guard)).Should().HaveCount(200);
    }

    private static Task<PoolEmpty> Send(IPoolCaller caller, string target, Guid instance, PoolCallClass callClass = PoolCallClass.Normal) =>
        caller.CallAsync(
            target,
            new InstanceRef(instance),
            PoolPluginJson.Default.InstanceRef,
            PoolProtocolJson.Default.PoolEmpty,
            new PoolCallOptions(Owner: PoolOwners.Instance(instance), Class: callClass, Route: new PoolRoute.Instance(instance)),
            CancellationToken.None);

    private void RegisterCommands(PoolHandlerRegistry handlers)
    {
        handlers.Handle(Held, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, async (_, _, _) =>
        {
            entered.Release();
            await release.Task;
            return new PoolEmpty();
        });
        handlers.Handle(Quick, PoolPluginJson.Default.InstanceRef, PoolProtocolJson.Default.PoolEmpty, (_, _, _) => Task.FromResult(new PoolEmpty()));
    }

    private async Task<IReadOnlyList<GrainPoolCaller>> CallersAsync(int backendReplicas)
    {
        var callers = new List<GrainPoolCaller>();
        for (var index = 0; index < backendReplicas; index++)
        {
            callers.Add(new GrainPoolCaller(EnvelopeCluster.PoolId, EnvelopeCluster.ClientsOf(await cluster.ClientAsync()), new PooledBindings(), $"backend-{index}", TimeProvider.System));
        }

        return callers;
    }

    private async Task EnteredAsync(int calls)
    {
        for (var index = 0; index < calls; index++)
        {
            (await entered.WaitAsync(Guard)).Should().BeTrue("{0} commands run at once, and {1} did", calls, index);
        }
    }
}
