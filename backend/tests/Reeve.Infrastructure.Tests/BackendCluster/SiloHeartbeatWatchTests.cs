using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.BackendCluster;

public sealed class SiloHeartbeatWatchTests
{
    private static readonly SiloAddress Own = Silo(1);
    private static readonly SiloAddress Peer = Silo(2);

    private readonly FakeTimeProvider time = new();
    private readonly IMembershipTable table = Substitute.For<IMembershipTable>();
    private readonly IClusterMembershipService membership = Substitute.For<IClusterMembershipService>();
    private readonly Dictionary<SiloAddress, (SiloStatus Status, DateTime Alive)> rows = [];
    private readonly SiloHeartbeatWatch watch;
    private string peerBuild = "1.0.0";

    public SiloHeartbeatWatchTests()
    {
        var details = Substitute.For<ILocalSiloDetails>();
        details.SiloAddress.Returns(Own);
        details.Name.Returns(new BackendSiloName("1.0.0", "own").Format());
        Write(Own);
        Write(Peer);
        table.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(Table()));
        watch = new SiloHeartbeatWatch(
            details,
            table,
            membership,
            time,
            NullLogger<SiloHeartbeatWatch>.Instance);
    }

    [Fact]
    public async Task A_peer_that_writes_nothing_while_this_silo_reaches_the_table_is_declared_dead()
    {
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);
        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());

        await RoundsAsync(1);

        await membership.Received(1).TryKill(Peer);
    }

    [Fact]
    public async Task A_silent_peer_that_is_still_active_is_declared_dead_again_in_the_next_round()
    {
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds + 2);

        await membership.Received(2).TryKill(Peer);
    }

    [Fact]
    public async Task A_peer_of_another_build_is_not_judged()
    {
        peerBuild = "0.9.0";

        await RoundsAsync(3 * SiloHeartbeatWatch.SilentRounds);

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    [Fact]
    public async Task A_peer_that_writes_now_and_then_stays()
    {
        for (var turn = 0; turn < 3; turn++)
        {
            await RoundsAsync(SiloHeartbeatWatch.SilentRounds);
            Write(Peer);
        }

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    [Fact]
    public async Task A_silo_that_reads_the_table_but_cannot_write_to_it_judges_nobody_until_it_writes_again()
    {
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);

        for (var round = 0; round <= SiloHeartbeatWatch.SilentRounds; round++)
        {
            await watch.RoundAsync(TestContext.Current.CancellationToken);
        }

        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);
        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());

        await RoundsAsync(1);
        await membership.Received(1).TryKill(Peer);
    }

    [Fact]
    public async Task A_round_that_does_not_reach_the_table_starts_the_count_again()
    {
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);
        table.ReadAllAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<MembershipTableData>(new IOException("cut")), _ => Task.FromResult(Table()));

        await RoundsAsync(1 + SiloHeartbeatWatch.SilentRounds);

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    [Fact]
    public async Task A_round_that_the_database_does_not_answer_is_given_up_and_starts_the_count_again()
    {
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);
        table.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(
            async call =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
                return Table();
            },
            _ => Task.FromResult(Table()));

        var stuck = watch.RoundAsync(TestContext.Current.CancellationToken);
        stuck.IsCompleted.Should().BeFalse();
        time.Advance(SiloHeartbeatWatch.RoundBudget);
        await stuck.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await RoundsAsync(SiloHeartbeatWatch.SilentRounds);

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    [Theory]
    [InlineData(SiloStatus.Joining)]
    [InlineData(SiloStatus.ShuttingDown)]
    [InlineData(SiloStatus.Dead)]
    public async Task Only_an_active_peer_is_judged(SiloStatus status)
    {
        rows[Peer] = (status, rows[Peer].Alive);

        await RoundsAsync(3 * SiloHeartbeatWatch.SilentRounds);

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    [Fact]
    public async Task A_silo_leaves_the_writing_of_its_own_heartbeat_to_Orleans()
    {
        await RoundsAsync(1);

        await table.DidNotReceiveWithAnyArgs().UpdateIAmAliveAsync(default!, default);
    }

    [Fact]
    public async Task The_rounds_run_from_the_start_of_an_active_silo_until_its_stop()
    {
        var rounds = 0;
        table.ReadAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref rounds);
            return Task.FromResult(Table());
        });
        ILifecycleObserver? observer = null;
        var lifecycle = Substitute.For<ISiloLifecycle>();
        lifecycle.Subscribe(Arg.Any<string>(), ServiceLifecycleStage.Active, Arg.Do<ILifecycleObserver>(subscribed => observer = subscribed));
        watch.Participate(lifecycle);

        await observer!.OnStart(TestContext.Current.CancellationToken);
        await Spin.UntilAsync(() =>
        {
            time.Advance(SiloHeartbeatWatch.Period);
            return Volatile.Read(ref rounds) >= 2;
        });
        await observer.OnStop(TestContext.Current.CancellationToken);
        var atStop = Volatile.Read(ref rounds);
        time.Advance(10 * SiloHeartbeatWatch.Period);

        Volatile.Read(ref rounds).Should().Be(atStop);
        watch.Dispose();
    }

    [Fact]
    public async Task A_silo_whose_database_refuses_the_connection_runs_on_and_declares_nobody_dead()
    {
        var details = Substitute.For<ILocalSiloDetails>();
        details.SiloAddress.Returns(Own);
        details.Name.Returns(new BackendSiloName("1.0.0", "own").Format());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<ClusterOptions>();
        services.AddSingleton(details);
        services.AddSingleton(membership);
        await using var silo = services.BuildServiceProvider();
        using var cutOff = SiloHeartbeatWatch.Over(silo, "Host=127.0.0.1;Port=1;Username=nobody");

        for (var round = 0; round <= SiloHeartbeatWatch.SilentRounds; round++)
        {
            await cutOff.RoundAsync(TestContext.Current.CancellationToken);
        }

        await membership.DidNotReceive().TryKill(Arg.Any<SiloAddress>());
    }

    private static SiloAddress Silo(byte host) => SiloAddress.New(new IPAddress([10, 0, 0, host]), 11111, host);

    private async Task RoundsAsync(int count)
    {
        for (var round = 0; round < count; round++)
        {
            Write(Own);
            await watch.RoundAsync(TestContext.Current.CancellationToken);
        }
    }

    private void Write(SiloAddress silo)
    {
        time.Advance(TimeSpan.FromSeconds(1));
        rows[silo] = (SiloStatus.Active, time.GetUtcNow().UtcDateTime);
    }

    private MembershipTableData Table() =>
        new(
            [
                .. rows.Select(row => Tuple.Create(
                    new MembershipEntry
                    {
                        SiloAddress = row.Key,
                        SiloName = new BackendSiloName(row.Key.Equals(Peer) ? peerBuild : "1.0.0", "replica").Format(),
                        Status = row.Value.Status,
                        IAmAliveTime = row.Value.Alive,
                    },
                    "etag")),
            ],
            new TableVersion(1, "etag"));
}
