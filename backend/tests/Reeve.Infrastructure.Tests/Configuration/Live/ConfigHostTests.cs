using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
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
    private readonly Channel<AlertRaiseRequest> raised = Channel.CreateUnbounded<AlertRaiseRequest>();
    private readonly Channel<string> cleared = Channel.CreateUnbounded<string>();
    private readonly ConfigSnapshot<int[], Numbers> accessSnapshot;
    private readonly ConfigSnapshot<int[], Numbers> helperSnapshot;
    private readonly ConfigHost host;

    public ConfigHostTests()
    {
        accessSnapshot = access.Snapshot(ConfigGroup.Access, time);
        helperSnapshot = helpers.Snapshot(ConfigGroup.Helpers, time);
        var alerts = Substitute.For<IAlertRegistry>();
        alerts.RaiseAsync(Arg.Do<AlertRaiseRequest>(request => raised.Writer.TryWrite(request)), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        alerts.ClearAsync(Arg.Do<string>(fingerprint => cleared.Writer.TryWrite(fingerprint)), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var replica = Substitute.For<IReplicaIdentity>();
        replica.ReplicaId.Returns("replica-1");
        host = new ConfigHost([accessSnapshot, helperSnapshot], bus, alerts, replica, time, NullLogger<ConfigHost>.Instance);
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
    public async Task The_second_failed_load_in_a_row_raises_an_alert_that_the_next_good_load_clears()
    {
        await StartAsync(accessLoads: false);
        var helperFingerprint = await cleared.NextAsync();

        time.Advance(Retry);
        (await access.NextAsync()).SetException(new InvalidOperationException("no database"));
        var alert = await raised.NextAsync();

        alert.Severity.Should().Be(IssueSeverity.Critical);
        alert.Payload.Message.Should().Contain("Access").And.Contain("replica-1");
        alert.Fingerprint.Hash.Should().NotBe(helperFingerprint);

        time.Advance(Retry);
        (await access.NextAsync()).SetResult([1]);
        (await cleared.NextAsync()).Should().Be(alert.Fingerprint.Hash);
    }

    [Fact]
    public async Task A_group_the_household_can_do_without_for_a_while_raises_a_warning()
    {
        await StartAsync(helpersLoad: false);

        time.Advance(Retry);
        (await helpers.NextAsync()).SetException(new InvalidOperationException("no database"));

        (await raised.NextAsync()).Severity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public async Task A_message_reloads_the_group_it_names()
    {
        await StartAsync();

        var delivery = bus.DeliverAsync(ClusterChannels.ConfigurationChanged, "Helpers");
        (await helpers.NextAsync()).SetResult([3]);
        await delivery.Guarded();
        await bus.DeliverAsync(ClusterChannels.ConfigurationChanged, "AGroupOfAnotherRelease").Guarded();

        helperSnapshot.Current.Values.Should().Equal(3);
        access.Started.Should().Be(1);
    }

    [Fact]
    public async Task Messages_that_may_have_been_lost_reload_every_group()
    {
        await StartAsync();

        var reconcile = bus.TriggerReconcileAsync(ClusterChannels.ConfigurationChanged);
        (await access.NextAsync()).SetResult([3]);
        (await helpers.NextAsync()).SetResult([4]);
        await reconcile.Guarded();

        accessSnapshot.Current.Values.Should().Equal(3);
        helperSnapshot.Current.Values.Should().Equal(4);
    }

    [Fact]
    public async Task Every_group_is_loaded_again_without_a_message()
    {
        await StartAsync();
        var again = Task.WhenAll(access.NextAsync(), helpers.NextAsync());

        while (!again.IsCompleted)
        {
            time.Advance(Retry);
            await Task.Yield();
        }

        foreach (var load in await again)
        {
            load.SetResult([5]);
        }
    }

    [Fact]
    public async Task A_stopped_host_listens_to_no_message()
    {
        await StartAsync();

        await host.StopAsync(CancellationToken.None).Guarded();

        bus.HandlerCount(ClusterChannels.ConfigurationChanged).Should().Be(0);
    }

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
