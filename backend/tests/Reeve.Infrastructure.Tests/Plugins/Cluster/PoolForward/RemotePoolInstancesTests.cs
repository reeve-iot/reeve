using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.ReplicaStatus;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Cluster.ReplicaStatus;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.PluginHost.Protocol.Plugins;
using Xunit;
using static Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward.RemoteRoster;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class RemotePoolInstancesTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly IReplicaRosterReader roster = Substitute.For<IReplicaRosterReader>();
    private readonly IOwnershipCoordinationMode coordination = Substitute.For<IOwnershipCoordinationMode>();
    private readonly FakeTimeProvider time = new(Now);
    private readonly Guid hostProcess = Guid.NewGuid();

    public RemotePoolInstancesTests() => coordination.IsClustered.Returns(true);

    private readonly List<IRemoteRefreshObserver> observers = [];

    private RemotePoolInstances Cache() =>
        new(roster, Options.Create(new ClusterOptions { StatusReportInterval = Interval }), coordination, time, () => observers, NullLogger<RemotePoolInstances>.Instance);

    private sealed class RecordingObserver : IRemoteRefreshObserver
    {
        public List<RemoteRefresh> Refreshes { get; } = [];

        public void OnRefreshed(RemoteRefresh refresh) => Refreshes.Add(refresh);
    }

    private sealed class ThrowingObserver : IRemoteRefreshObserver
    {
        public void OnRefreshed(RemoteRefresh refresh) => throw new InvalidOperationException("the observer failed");
    }

    private void Reads(params ReplicaStatusReport[] hosts) => roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(Of(hosts)));

    private void Fails() => roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new InvalidOperationException("database down")));

    [Fact]
    public async Task An_instance_a_counted_host_reports_is_an_entry_with_what_the_report_carries()
    {
        var instance = Instance(
            contracts: [InstanceContracts.Input, InstanceContracts.HttpEndpoint], httpEndpoints: false,
            discovery: "Fixture.Provider", onboardingKind: "fixture", onboardingName: "Fixture", version: "1.2.3", loadedSha: "aaa", pendingSha: "bbb");
        var replica = Guid.NewGuid();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, instance)));
        var cache = Cache();

        await cache.RefreshAsync(default);

        var entry = cache.EntryOf(instance.InstanceId)!;
        entry.PluginTypeId.Should().Be("pool-fixture");
        entry.PoolId.Should().Be("garage");
        entry.PoolReplicaId.Should().Be(replica);
        entry.Host.Should().Be(new Reeve.Application.Abstractions.ReplicaProcess("reeve-1", hostProcess));
        entry.Incarnation.Should().Be(3);
        entry.Contracts.Should().BeEquivalentTo(InstanceContracts.Input, InstanceContracts.HttpEndpoint);
        (entry.LoadedSha, entry.PendingSha).Should().Be(("aaa", "bbb"));
        (entry.DiscoveryProviderType, entry.OnboardingKind, entry.OnboardingDisplayName, entry.PluginVersion, entry.HttpEndpoints).Should()
            .Be(("Fixture.Provider", "fixture", "Fixture", "1.2.3", false));
        cache.Entries().Should().ContainSingle();
    }

    [Fact]
    public async Task An_instance_without_the_members_an_older_report_lacks_is_skipped()
    {
        var older = new HostedInstanceStatus(Guid.NewGuid(), 2);
        var withoutGrant = Instance(httpEndpoints: null);
        var withoutContracts = new HostedInstanceStatus(Guid.NewGuid(), 2, "pool-fixture", null, null, null, null, null, true);
        var full = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, older, withoutGrant, withoutContracts, full)));
        var cache = Cache();

        await cache.RefreshAsync(default);

        cache.Entries().Select(entry => entry.InstanceId).Should().Equal(full.InstanceId);
    }

    [Fact]
    public async Task A_host_whose_report_names_no_process_is_skipped()
    {
        Reads(Report("reeve-1", null, Pool("garage", null, null, Instance())));
        var cache = Cache();

        await cache.RefreshAsync(default);

        cache.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task An_instance_two_hosts_both_report_is_not_known()
    {
        var shared = Guid.NewGuid();
        var kept = Instance();
        Reads(
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance(shared), kept)),
            Report("reeve-2", Guid.NewGuid(), Pool("cellar", null, null, Instance(shared))));
        var cache = Cache();

        await cache.RefreshAsync(default);

        cache.EntryOf(shared).Should().BeNull();
        cache.Entries().Select(entry => entry.InstanceId).Should().Equal(kept.InstanceId);
    }

    [Fact]
    public void Nothing_is_known_before_the_first_read()
    {
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, Instance())));

        Cache().Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_refresh_keeps_the_last_table_until_it_is_older_than_the_stale_age_and_then_nothing_is_known()
    {
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, instance)));
        var cache = Cache();
        await cache.RefreshAsync(default);
        Fails();

        time.Advance(ReplicaRosterReader.ReportStaleAfter);
        await cache.RefreshAsync(default);
        cache.EntryOf(instance.InstanceId).Should().NotBeNull();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RefreshAsync(default);
        cache.EntryOf(instance.InstanceId).Should().BeNull();
        cache.Entries().Should().BeEmpty();
    }

    [Fact]
    public async Task The_host_of_a_pool_is_its_process_and_pool_replica_even_when_the_pool_runs_no_instance()
    {
        var replica = Guid.NewGuid();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica)));
        var cache = Cache();

        await cache.RefreshAsync(default);

        cache.HostOf("garage").Should().Be((new Reeve.Application.Abstractions.ReplicaProcess("reeve-1", hostProcess), replica));
        cache.Entries().Should().BeEmpty();
        cache.HostOf("cellar").Should().BeNull();
    }

    [Fact]
    public async Task The_host_of_a_pool_is_not_known_once_the_table_is_older_than_the_stale_age()
    {
        Reads(Report("reeve-1", hostProcess, Pool("garage")));
        var cache = Cache();
        await cache.RefreshAsync(default);
        Fails();

        time.Advance(ReplicaRosterReader.ReportStaleAfter);
        await cache.RefreshAsync(default);
        cache.HostOf("garage").Should().NotBeNull();

        time.Advance(TimeSpan.FromMilliseconds(1));
        await cache.RefreshAsync(default);
        cache.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task A_pool_whose_host_report_names_no_process_has_no_host()
    {
        Reads(Report("reeve-1", null, Pool("garage")));
        var cache = Cache();

        await cache.RefreshAsync(default);

        cache.HostOf("garage").Should().BeNull();
    }

    [Fact]
    public async Task The_host_of_a_pool_changes_with_the_next_read()
    {
        var other = Guid.NewGuid();
        var replica = Guid.NewGuid();
        Reads(Report("reeve-1", hostProcess, Pool("garage")));
        var cache = Cache();
        await cache.RefreshAsync(default);

        Reads(Report("reeve-2", other, Pool("garage", replica)));
        await cache.RefreshAsync(default);

        cache.HostOf("garage").Should().Be((new Reeve.Application.Abstractions.ReplicaProcess("reeve-2", other), replica));
    }

    [Fact]
    public async Task The_table_is_known_after_a_read_until_it_is_older_than_the_stale_age_and_is_not_known_before_the_first_read_or_after_it()
    {
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, Instance())));
        var cache = Cache();
        cache.IsKnown.Should().BeFalse();

        await cache.RefreshAsync(default);
        cache.IsKnown.Should().BeTrue();

        Fails();
        await cache.RefreshAsync(default);
        cache.IsKnown.Should().BeTrue();

        time.Advance(ReplicaRosterReader.ReportStaleAfter + TimeSpan.FromSeconds(1));
        cache.IsKnown.Should().BeFalse();
    }

    [Fact]
    public void Without_a_cluster_the_table_counts_as_known_because_nothing_is_remote()
    {
        coordination.IsClustered.Returns(false);

        Cache().IsKnown.Should().BeTrue();
    }

    [Fact]
    public async Task A_read_that_works_again_makes_the_table_known_again()
    {
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, instance)));
        var cache = Cache();
        await cache.RefreshAsync(default);
        Fails();
        time.Advance(ReplicaRosterReader.ReportStaleAfter + TimeSpan.FromSeconds(1));
        await cache.RefreshAsync(default);

        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, instance)));
        await cache.RefreshAsync(default);

        cache.EntryOf(instance.InstanceId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_cancelled_refresh_is_not_swallowed()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromException<ReplicaRoster>(new OperationCanceledException(cancelled.Token)));

        var refresh = async () => await Cache().RefreshAsync(cancelled.Token);

        await refresh.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_forgotten_entry_is_hidden_while_the_table_still_lists_it_and_comes_back_once_the_table_drops_it_and_lists_it_again()
    {
        var instance = Instance();
        var report = Report("reeve-1", hostProcess, Pool("garage", Guid.NewGuid(), null, instance));
        Reads(report);
        var cache = Cache();
        await cache.RefreshAsync(default);
        var key = cache.EntryOf(instance.InstanceId)!.Key;

        cache.Forget(key);
        await cache.RefreshAsync(default);
        cache.EntryOf(instance.InstanceId).Should().BeNull();
        cache.Entries().Should().BeEmpty();

        Reads(Report("reeve-1", hostProcess, Pool("garage")));
        await cache.RefreshAsync(default);
        Reads(report);
        await cache.RefreshAsync(default);
        cache.EntryOf(instance.InstanceId).Should().NotBeNull();
    }

    [Fact]
    public async Task A_host_that_changes_gives_another_key_and_a_forgotten_one_does_not_hide_it()
    {
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", Guid.NewGuid(), null, instance)));
        var cache = Cache();
        await cache.RefreshAsync(default);
        var forgottenKey = cache.EntryOf(instance.InstanceId)!.Key;
        cache.Forget(forgottenKey);

        Reads(Report("reeve-2", Guid.NewGuid(), Pool("garage", Guid.NewGuid(), null, instance)));
        await cache.RefreshAsync(default);

        var entry = cache.EntryOf(instance.InstanceId)!;
        entry.Key.Should().NotBe(forgottenKey);
        entry.Host.ReplicaId.Should().Be("reeve-2");
    }

    [Fact]
    public async Task The_cache_reads_the_roster_once_when_it_starts_and_once_per_status_interval_afterwards()
    {
        var reads = new SemaphoreSlim(0);
        roster.ReadAsync(default).ReturnsForAnyArgs(_ =>
        {
            reads.Release();
            return Task.FromResult(Of());
        });
        var cache = Cache();

        await cache.StartAsync(default);
        await reads.WaitAsync(Guard);
        time.Advance(Interval);
        await reads.WaitAsync(Guard);
        time.Advance(Interval);
        await reads.WaitAsync(Guard);
        await cache.StopAsync(default);

        roster.ReceivedCalls().Count().Should().Be(3);
    }

    [Fact]
    public async Task Without_a_cluster_the_cache_never_reads_the_roster()
    {
        coordination.IsClustered.Returns(false);
        var cache = Cache();

        await cache.StartAsync(default);
        await cache.ExecuteTask!.WaitAsync(Guard);
        await cache.StopAsync(default);

        roster.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_refresh_hands_the_observers_the_processes_of_the_running_members_and_the_host_process_of_each_pool()
    {
        var other = Guid.NewGuid();
        Reads(
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance())),
            Report("reeve-2", other, Pool("cellar")));
        var observer = new RecordingObserver();
        observers.Add(observer);

        await Cache().RefreshAsync(default);

        var refresh = observer.Refreshes.Should().ContainSingle().Which;
        refresh.RunningProcesses.Should().BeEquivalentTo([hostProcess, other]);
        refresh.PoolHostProcesses.Should().BeEquivalentTo(new Dictionary<string, Guid> { ["garage"] = hostProcess, ["cellar"] = other });
    }

    [Fact]
    public async Task A_refresh_says_a_feed_is_subscribed_when_another_replicas_pool_reports_one()
    {
        Reads(
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance()) with { FeedSubscribed = true }),
            Report("reeve-2", Guid.NewGuid(), Pool("cellar")));
        var observer = new RecordingObserver();
        observers.Add(observer);

        await Cache().RefreshAsync(default);

        observer.Refreshes.Single().FeedSubscribed.Should().BeTrue();
    }

    [Fact]
    public async Task A_refresh_says_no_feed_is_subscribed_when_only_this_replicas_own_pools_hold_one_or_the_reports_lack_the_flag()
    {
        Reads(
            Report(Self, Guid.NewGuid(), Pool("attic") with { FeedSubscribed = true }),
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance()) with { FeedSubscribed = false }),
            Report("reeve-2", Guid.NewGuid(), Pool("cellar")));
        var observer = new RecordingObserver();
        observers.Add(observer);

        await Cache().RefreshAsync(default);

        observer.Refreshes.Single().FeedSubscribed.Should().BeFalse();
    }

    [Fact]
    public async Task A_running_member_without_a_fresh_report_or_without_a_process_id_is_not_among_the_running_processes()
    {
        roster.ReadAsync(default).ReturnsForAnyArgs(Task.FromResult(Of(
            ["reeve-silent"],
            Report("reeve-1", hostProcess, Pool("garage", null, null, Instance())),
            Report("reeve-old", null, Pool("cellar")))));
        var observer = new RecordingObserver();
        observers.Add(observer);

        await Cache().RefreshAsync(default);

        observer.Refreshes.Single().RunningProcesses.Should().BeEquivalentTo([hostProcess]);
    }

    [Fact]
    public async Task A_refresh_that_fails_to_read_the_roster_notifies_no_observer()
    {
        Fails();
        var observer = new RecordingObserver();
        observers.Add(observer);

        await Cache().RefreshAsync(default);

        observer.Refreshes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_observer_that_throws_neither_stops_the_other_observers_nor_the_table()
    {
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, instance)));
        var after = new RecordingObserver();
        observers.Add(new ThrowingObserver());
        observers.Add(after);
        var cache = Cache();

        await cache.RefreshAsync(default);

        after.Refreshes.Should().ContainSingle();
        cache.EntryOf(instance.InstanceId).Should().NotBeNull();
    }

    private (RemotePoolInstances Cache, RecordingObserver Observer) CacheWithObserver()
    {
        var observer = new RecordingObserver();
        observers.Add(observer);
        return (Cache(), observer);
    }

    [Fact]
    public async Task Every_entry_of_the_first_read_is_started_because_no_table_was_held()
    {
        var first = Instance();
        var second = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", null, null, first, second)));
        var (cache, observer) = CacheWithObserver();

        await cache.RefreshAsync(default);

        observer.Refreshes.Single().Started.Should().BeEquivalentTo([first.InstanceId, second.InstanceId]);
    }

    [Fact]
    public async Task An_entry_whose_key_is_unchanged_is_not_started_again_and_a_new_instance_is_started()
    {
        var replica = Guid.NewGuid();
        var known = Instance();
        var added = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, known)));
        var (cache, observer) = CacheWithObserver();
        await cache.RefreshAsync(default);

        time.Advance(Interval);
        await cache.RefreshAsync(default);
        time.Advance(Interval);
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, known, added)));
        await cache.RefreshAsync(default);

        observer.Refreshes.Select(refresh => refresh.Started).Should().SatisfyRespectively(
            first => first.Should().Equal(known.InstanceId),
            unchanged => unchanged.Should().BeEmpty(),
            addedOnly => addedOnly.Should().Equal(added.InstanceId));
    }

    [Fact]
    public async Task A_new_incarnation_of_an_instance_is_started()
    {
        var replica = Guid.NewGuid();
        var id = Guid.NewGuid();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, Instance(id, incarnation: 3))));
        var (cache, observer) = CacheWithObserver();
        await cache.RefreshAsync(default);

        time.Advance(Interval);
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, Instance(id, incarnation: 4))));
        await cache.RefreshAsync(default);

        observer.Refreshes.Last().Started.Should().Equal(id);
    }

    [Fact]
    public async Task The_same_instance_under_a_new_host_process_or_a_new_pool_replica_is_started()
    {
        var replica = Guid.NewGuid();
        var id = Guid.NewGuid();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, Instance(id))));
        var (cache, observer) = CacheWithObserver();
        await cache.RefreshAsync(default);

        time.Advance(Interval);
        Reads(Report("reeve-1", Guid.NewGuid(), Pool("garage", replica, null, Instance(id))));
        await cache.RefreshAsync(default);
        time.Advance(Interval);
        Reads(Report("reeve-1", Guid.NewGuid(), Pool("garage", Guid.NewGuid(), null, Instance(id))));
        await cache.RefreshAsync(default);

        observer.Refreshes.Skip(1).Select(refresh => refresh.Started).Should().AllSatisfy(started => started.Should().Equal(id));
    }

    [Fact]
    public async Task A_read_after_the_held_table_went_stale_starts_every_entry()
    {
        var replica = Guid.NewGuid();
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, instance)));
        var (cache, observer) = CacheWithObserver();
        await cache.RefreshAsync(default);

        time.Advance(ReplicaRosterReader.ReportStaleAfter + TimeSpan.FromSeconds(1));
        await cache.RefreshAsync(default);

        observer.Refreshes.Last().Started.Should().Equal(instance.InstanceId);
    }

    [Fact]
    public async Task A_read_after_a_failed_read_compares_with_the_table_that_is_still_fresh()
    {
        var replica = Guid.NewGuid();
        var instance = Instance();
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, instance)));
        var (cache, observer) = CacheWithObserver();
        await cache.RefreshAsync(default);
        time.Advance(Interval);
        Fails();
        await cache.RefreshAsync(default);
        time.Advance(Interval);
        Reads(Report("reeve-1", hostProcess, Pool("garage", replica, null, instance)));

        await cache.RefreshAsync(default);

        observer.Refreshes.Should().HaveCount(2);
        observer.Refreshes.Last().Started.Should().BeEmpty();
    }
}
