using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Abstractions;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.Tests.Configuration.Live;

public sealed class ConfigHostTests : IAsyncLifetime
{
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(5);

    private readonly ObservedTime time = new();
    private readonly FakeClusterBus bus = new();
    private readonly ScriptedLoads access = new();
    private readonly ScriptedLoads helpers = new();
    private readonly ConfigSnapshot<int[], Numbers> accessSnapshot;
    private readonly ConfigSnapshot<int[], Numbers> helperSnapshot;
    private readonly ConfigHost host;

    public ConfigHostTests()
    {
        accessSnapshot = access.Snapshot(ConfigGroup.Access, time);
        helperSnapshot = helpers.Snapshot(ConfigGroup.Helpers, time);
        IConfigSnapshot[] snapshots = [accessSnapshot, helperSnapshot];
        var channel = new ChangeChannel(snapshots, [], [], [], bus, time, NullLogger<ChangeChannel>.Instance);
        host = new ConfigHost(snapshots, channel, bus, time);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await host.StopAsync(CancellationToken.None);
        host.Dispose();
    }

    [Fact]
    public async Task The_first_load_of_every_group_is_over_before_anything_else_starts()
    {
        var starting = host.StartingAsync(CancellationToken.None);
        (await access.NextAsync()).SetResult([1]);
        var slow = await helpers.NextAsync();

        starting.IsCompleted.Should().BeFalse();
        slow.SetResult([2]);
        await starting.Guarded();

        accessSnapshot.Current.Values.Should().Equal(1);
        helperSnapshot.Current.Values.Should().Equal(2);
    }

    [Fact]
    public async Task A_group_whose_first_load_failed_is_tried_again_while_the_others_serve()
    {
        await StartAsync(accessLoads: false);
        helperSnapshot.Current.Values.Should().Equal(2);
        var loaded = ChangeOf(accessSnapshot);

        time.Advance(Retry);
        (await access.NextAsync()).SetResult([1]);
        await loaded.Guarded();

        accessSnapshot.Current.Values.Should().Equal(1);
        helpers.Started.Should().Be(1);
    }

    [Fact]
    public async Task A_message_reloads_the_group_it_names()
    {
        await StartAsync();

        var loaded = ChangeOf(helperSnapshot);

        await bus.DeliverAsync(ClusterChannels.Changes, Naming("Helpers")).Guarded();
        (await helpers.NextAsync()).SetResult([3]);
        await loaded.Guarded();
        await bus.DeliverAsync(ClusterChannels.Changes, Naming("AGroupOfAnotherRelease")).Guarded();

        helperSnapshot.Current.Values.Should().Equal(3);
        access.Started.Should().Be(1);
    }

    [Fact]
    public async Task Messages_that_may_have_been_lost_reload_every_group()
    {
        await StartAsync();

        var reconcile = bus.TriggerReconcileAsync(ClusterChannels.Changes);
        (await access.NextAsync()).SetResult([3]);
        (await helpers.NextAsync()).SetResult([4]);
        await reconcile.Guarded();

        accessSnapshot.Current.Values.Should().Equal(3);
        helperSnapshot.Current.Values.Should().Equal(4);
    }

    [Fact]
    public async Task A_stopped_host_listens_to_no_message()
    {
        await StartAsync();

        await host.StopAsync(CancellationToken.None).Guarded();

        bus.HandlerCount(ClusterChannels.Changes).Should().Be(0);
    }

    private static ChangeMessage Naming(string group) => new([new ChangedGroup(group, null)], []);

    private static Task ChangeOf(ConfigSnapshot<int[], Numbers> snapshot)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        snapshot.Changed += () => changed.TrySetResult();
        return changed.Task;
    }

    private static void Answer(TaskCompletionSource<int[]> load, bool succeeds, int row)
    {
        if (succeeds)
        {
            load.SetResult([row]);
        }
        else
        {
            load.SetException(new InvalidOperationException("no database"));
        }
    }

    private async Task StartAsync(bool accessLoads = true, bool helpersLoad = true)
    {
        var starting = host.StartingAsync(CancellationToken.None);
        Answer(await access.NextAsync(), accessLoads, 1);
        Answer(await helpers.NextAsync(), helpersLoad, 2);
        await starting.Guarded();
        await host.StartAsync(CancellationToken.None);
        await time.TimerStartedAsync(Retry);
        await time.TimerStartedAsync(Retry);
    }
}
