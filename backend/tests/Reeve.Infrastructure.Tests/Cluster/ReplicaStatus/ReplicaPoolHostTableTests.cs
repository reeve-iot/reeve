using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Cluster.ReplicaStatus;

public sealed class ReplicaPoolHostTableTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly IReplicaBootStateStore bootState = Substitute.For<IReplicaBootStateStore>();
    private readonly IClusterStatus status = Substitute.For<IClusterStatus>();
    private readonly IOwnershipCoordinationMode mode = Substitute.For<IOwnershipCoordinationMode>();
    private readonly IPoolPresence presence = Substitute.For<IPoolPresence>();
    private readonly IPoolPlacements placements = Substitute.For<IPoolPlacements>();
    private readonly IPluginInstanceManager manager = Substitute.For<IPluginInstanceManager>();
    private readonly FakeTimeProvider time = new(Now);
    private readonly Guid ownProcess = Guid.NewGuid();
    private readonly ReplicaProcessIdentity processIdentity;

    public ReplicaPoolHostTableTests()
    {
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("reeve-0");
        processIdentity = new ReplicaProcessIdentity(identity);
        presence.Live().Returns([]);
        placements.RunningPools().Returns(new Dictionary<Guid, string>());
        Rows("reeve-0", "reeve-1", "reeve-2");
    }

    private ReplicaPoolHostTable Table(bool clustered = true, Microsoft.Extensions.Logging.ILogger<ReplicaPoolHostTable>? logger = null, Func<Guid, bool>? holdsFeedSubscription = null)
    {
        mode.IsClustered.Returns(clustered);
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var reader = new ReplicaRosterReader(bootState, status, time, new RecoveryReplicaIdentity("reeve-0"), mode,
            Options.Create(new CoordinationOptions()), clock, NullLogger<ReplicaRosterReader>.Instance);
        return new ReplicaPoolHostTable(reader, new LocalHostedPools(presence, TestPoolLaunches.Child(), placements, manager, Substitute.For<IPluginAssemblyChangeStore>(), holdsFeedSubscription),
            processIdentity, logger ?? NullLogger<ReplicaPoolHostTable>.Instance);
    }

    private void Rows(params string[] ids) =>
        bootState.ReadAllAsync(default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<ReplicaBootStateRow>>(
            [.. ids.Select(id => new ReplicaBootStateRow(id, 0, Now.AddDays(-99), null, null))]));

    private void Members(params ClusterMemberStatus[] members) =>
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(new ClusterStatusRead { ReadAt = Now, Members = members }));

    private static HostedPoolStatus Hosted(string poolId, DateTimeOffset since, Guid? replica = null, params HostedInstanceStatus[] instances) =>
        new(poolId, replica ?? Guid.NewGuid(), since, "build-1", instances);

    private static ClusterStatusSection Reeve(Guid processId, TimeSpan age, IReadOnlyList<HostedPoolStatus>? hosted) => new()
    {
        Name = ReeveStatusSection.SectionName,
        Age = age,
        Values = JsonSerializer.SerializeToElement(new ReeveStatusValues
        {
            ProcessId = processId,
            ProcessStartedAtUtc = Now.AddHours(-1),
            SafeMode = false,
            PluginFaultsKnown = true,
            FaultedPlugins = [],
            PluginsWaitingForSecret = [],
            SecretProvidersKnown = true,
            SecretProviders = [],
            HeldUnitKinds = [],
            HostedPools = hosted,
        }.ToSectionValues()),
    };

    private static ClusterMemberStatus Member(string id, string state, bool leaseValid, ClusterStatusSection section) => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = Now.AddSeconds(leaseValid ? 20 : -5),
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = Now.AddHours(-1),
        Version = "7.5.0+abc",
        Protocol = 1,
        Sections = [section],
        Fences = [],
    };

    private static ClusterMemberStatus Active(string id, TimeSpan age, params HostedPoolStatus[] hosted) =>
        Member(id, "active", true, Reeve(Guid.NewGuid(), age, hosted));

    private void OwnSession(string poolId, DateTimeOffset since, Guid replicaId, params (Guid Instance, long Incarnation)[] instances)
    {
        presence.Live().Returns([new PoolPresence(
            new PoolReplica(poolId, new PoolReplicaId(replicaId), 4242, Substitute.For<IPoolCaller>(), CancellationToken.None), since, true)]);
        placements.RunningPools().Returns(instances.ToDictionary(item => item.Instance, _ => poolId));
        foreach (var (instance, incarnation) in instances)
            manager.GetPluginIncarnation(instance).Returns(new PluginIncarnation(Substitute.For<IReevePlugin>(), incarnation));
    }

    [Fact]
    public async Task Each_pool_is_named_by_the_fresh_report_of_the_running_member_that_lists_it()
    {
        var garage = Guid.NewGuid();
        var instance = new HostedInstanceStatus(Guid.NewGuid(), 4);
        var processId = Guid.NewGuid();
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "active", true, Reeve(processId, TimeSpan.FromSeconds(3), [Hosted("garage", Now.AddMinutes(-2), garage, instance)])),
            Active("reeve-2", TimeSpan.Zero, Hosted("cellar", Now.AddMinutes(-1))));

        var hosts = await Table().ReadAsync();

        hosts.Known.Should().BeTrue();
        var host = hosts.HostOf("garage")!;
        (host.HostReplicaId, host.HostProcessId, host.PoolReplicaId, host.SinceUtc, host.Build).Should()
            .Be(("reeve-1", processId, garage, Now.AddMinutes(-2), "build-1"));
        host.Instances.Should().Equal(instance);
        hosts.HostOf("cellar")!.HostReplicaId.Should().Be("reeve-2");
        hosts.HostOf("attic").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_reports_that_it_holds_a_feed_subscription_whether_another_member_or_this_replica_hosts_it()
    {
        var own = Guid.NewGuid();
        OwnSession("attic", Now.AddMinutes(-3), own);
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Active("reeve-1", TimeSpan.Zero, Hosted("garage", Now.AddMinutes(-2)) with { FeedSubscribed = true }),
            Active("reeve-2", TimeSpan.Zero, Hosted("cellar", Now.AddMinutes(-1)), Hosted("shed", Now.AddMinutes(-1)) with { FeedSubscribed = false }));

        var hosts = await Table(holdsFeedSubscription: replica => replica == own).ReadAsync();

        hosts.HostOf("garage")!.FeedSubscribed.Should().BeTrue();
        hosts.HostOf("attic")!.FeedSubscribed.Should().BeTrue();
        hosts.HostOf("cellar")!.FeedSubscribed.Should().BeFalse();
        hosts.HostOf("shed")!.FeedSubscribed.Should().BeFalse();
    }

    [Fact]
    public async Task A_stale_report_names_no_host()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Active("reeve-1", ReplicaRosterReader.ReportStaleAfter + TimeSpan.FromSeconds(1), Hosted("garage", Now)));

        var hosts = await Table().ReadAsync();

        hosts.Known.Should().BeTrue();
        hosts.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_draining_member_that_keeps_its_lease_does_not_count_even_with_the_later_since()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "draining", true, Reeve(Guid.NewGuid(), TimeSpan.FromSeconds(2), [Hosted("garage", Now)])),
            Active("reeve-2", TimeSpan.Zero, Hosted("garage", Now.AddMinutes(-10))));

        var hosts = await Table().ReadAsync();

        hosts.HostOf("garage")!.HostReplicaId.Should().Be("reeve-2");
    }

    [Fact]
    public async Task A_fenced_member_with_a_fresh_report_names_no_host()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "fenced", false, Reeve(Guid.NewGuid(), TimeSpan.FromSeconds(2), [Hosted("garage", Now)])));

        var hosts = await Table().ReadAsync();

        hosts.Known.Should().BeTrue();
        hosts.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_member_in_a_state_the_code_does_not_know_does_not_count_even_with_a_valid_lease_and_the_latest_since()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "paused", true, Reeve(Guid.NewGuid(), TimeSpan.FromSeconds(2), [Hosted("garage", Now)])),
            Active("reeve-2", TimeSpan.Zero, Hosted("garage", Now.AddMinutes(-10))));

        (await Table().ReadAsync()).HostOf("garage")!.HostReplicaId.Should().Be("reeve-2");
    }

    [Fact]
    public async Task A_joining_member_with_a_valid_lease_counts()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "joining", true, Reeve(Guid.NewGuid(), TimeSpan.Zero, [Hosted("garage", Now)])));

        (await Table().ReadAsync()).HostOf("garage")!.HostReplicaId.Should().Be("reeve-1");
    }

    [Fact]
    public async Task A_member_whose_lease_is_not_valid_does_not_count()
    {
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Member("reeve-1", "active", false, Reeve(Guid.NewGuid(), TimeSpan.FromSeconds(2), [Hosted("garage", Now)])));

        (await Table().ReadAsync()).HostOf("garage").Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_running_members_naming_one_pool_the_latest_since_wins_whatever_the_order(bool laterFirst)
    {
        var later = Active("reeve-2", TimeSpan.Zero, Hosted("garage", Now.AddMinutes(-1)));
        var earlier = Active("reeve-1", TimeSpan.Zero, Hosted("garage", Now.AddMinutes(-5)));
        Members([Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])), .. laterFirst ? new[] { later, earlier } : [earlier, later]]);

        (await Table().ReadAsync()).HostOf("garage")!.HostReplicaId.Should().Be("reeve-2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Equal_sinces_are_settled_by_the_lower_replica_id_whatever_the_order(bool lowerFirst)
    {
        var lower = Active("reeve-1", TimeSpan.Zero, Hosted("garage", Now));
        var higher = Active("reeve-2", TimeSpan.Zero, Hosted("garage", Now));
        Members([Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])), .. lowerFirst ? new[] { lower, higher } : [higher, lower]]);

        (await Table().ReadAsync()).HostOf("garage")!.HostReplicaId.Should().Be("reeve-1");
    }

    [Fact]
    public async Task The_own_session_wins_over_a_report_with_a_later_since()
    {
        var own = Guid.NewGuid();
        var instance = Guid.NewGuid();
        OwnSession("garage", Now.AddMinutes(-30), own, (instance, 2));
        Members(
            Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])),
            Active("reeve-1", TimeSpan.Zero, Hosted("garage", Now)));

        var host = (await Table().ReadAsync()).HostOf("garage")!;

        (host.HostReplicaId, host.HostProcessId, host.PoolReplicaId, host.SinceUtc, host.Build).Should()
            .Be(("reeve-0", (Guid?)processIdentity.Local.ProcessId, own, Now.AddMinutes(-30), PoolBuild.Current));
        host.Instances.Should().Equal(new HostedInstanceStatus(instance, 2));
    }

    [Fact]
    public async Task The_own_report_without_a_local_session_names_no_host()
    {
        Members(Active("reeve-0", TimeSpan.FromSeconds(20), Hosted("garage", Now.AddMinutes(-3))));

        var hosts = await Table().ReadAsync();

        hosts.Known.Should().BeTrue();
        hosts.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_failed_roster_read_is_not_known_and_names_no_host()
    {
        OwnSession("garage", Now, Guid.NewGuid());
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ClusterStatusRead>(new InvalidOperationException("database down")));

        var hosts = await Table().ReadAsync();

        hosts.Known.Should().BeFalse();
        hosts.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task An_outage_of_the_roster_reads_logs_one_Warning_then_Debug_and_one_Information_on_recovery()
    {
        var log = new Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.RecordingLog<ReplicaPoolHostTable>();
        var table = Table(logger: log);
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ClusterStatusRead>(new InvalidOperationException("database down")));

        await table.ReadAsync();
        await table.ReadAsync();
        await table.ReadAsync();

        log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Should().ContainSingle();
        log.At(Microsoft.Extensions.Logging.LogLevel.Debug).Should().HaveCount(2);
        log.At(Microsoft.Extensions.Logging.LogLevel.Information).Should().BeEmpty();

        Members(Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])));
        await table.ReadAsync();
        await table.ReadAsync();

        log.At(Microsoft.Extensions.Logging.LogLevel.Information).Should().ContainSingle();
        log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Should().ContainSingle();

        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ClusterStatusRead>(new InvalidOperationException("database down")));
        await table.ReadAsync();

        log.At(Microsoft.Extensions.Logging.LogLevel.Warning).Should().HaveCount(2, "a new outage starts with a Warning again");
    }

    [Fact]
    public async Task A_cancelled_read_is_not_answered_as_not_known()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        status.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ClusterStatusRead>(new OperationCanceledException(cancelled.Token)));

        var read = async () => await Table().ReadAsync(cancelled.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Without_a_cluster_the_table_is_the_local_sessions()
    {
        var own = Guid.NewGuid();
        OwnSession("garage", Now, own);
        Members(Member("reeve-0", "active", true, Reeve(ownProcess, TimeSpan.Zero, [])));

        var hosts = await Table(clustered: false).ReadAsync();

        hosts.Known.Should().BeTrue();
        hosts.All.Should().ContainSingle().Which.Should().BeEquivalentTo(hosts.HostOf("garage"));
        hosts.HostOf("garage")!.PoolReplicaId.Should().Be(own);
    }
}
