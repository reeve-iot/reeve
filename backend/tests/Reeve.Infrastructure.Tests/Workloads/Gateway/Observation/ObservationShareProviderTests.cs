using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Workloads.Gateway.Observation;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationShareProviderTests
{
    private const long MiB = WorkloadObservationReplicationOptions.MiB;

    private static readonly WorkloadObservationReplicationOptions Options = new()
    {
        TotalBudgetBytes = 16 * MiB,
        PerStreamBudgetBytes = 16 * MiB,
        InstanceCountCacheSeconds = 10,
    };

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private readonly FakeTimeProvider _time = new();
    private readonly RecordingLogger _log = new();
    private long _count = 1;
    private Exception? _failure;
    private int _calls;

    private readonly IClusterStatus _status = Substitute.For<IClusterStatus>();
    private readonly IReplicaIdentity _identity = Substitute.For<IReplicaIdentity>();
    private IReadOnlyList<ClusterMemberStatus> _members = [];

    private ObservationShareProvider Build() => new(
        ct =>
        {
            Interlocked.Increment(ref _calls);
            ct.ThrowIfCancellationRequested();
            return _failure is { } failure ? Task.FromException<long>(failure) : Task.FromResult(_count);
        },
        Microsoft.Extensions.Options.Options.Create(Options),
        _time,
        ObservationTestTelemetry.Metrics(), _log);

    private ObservationShareProvider BuildLive(Func<CancellationToken, Task<long>>? count = null,
        CancellationToken shutdown = default, ObservationMetrics? metrics = null,
        WorkloadObservationReplicationOptions? options = null)
    {
        var mode = LiveMode();
        return new ObservationShareProvider(count ?? CountOne, _status, _identity,
            mode, Microsoft.Extensions.Options.Options.Create(options ?? DerivedOptions),
            _time,
            metrics ?? ObservationTestTelemetry.Metrics(), _log, shutdown);
    }

    private Task<long> CountOne(CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return Task.FromResult(1L);
    }

    private static async Task<T> HangUntilCancelled<T>(TaskCompletionSource entered, CancellationToken ct)
    {
        entered.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        return default!;
    }

    private static async Task RefreshViaShareReadAsync(ObservationShareProvider provider)
    {
        await provider.GetShareAsync(CancellationToken.None);
        await provider.RefreshCompletion.WaitAsync(Bound);
    }

    private static ClusterMemberStatus Member(string id, string state = "active", bool leaseValid = true) => new()
    {
        ReplicaId = id,
        Epoch = 1,
        State = state,
        LeaseExpiresAt = DateTimeOffset.UtcNow.AddSeconds(leaseValid ? 20 : -5),
        LeaseValid = leaseValid,
        AppliedSeq = 0,
        ServingSince = null,
        Version = "test",
        Protocol = 1,
        Sections = [],
        Fences = [],
    };

    private static ClusterStatusRead Read(IReadOnlyList<ClusterMemberStatus> members) =>
        new() { ReadAt = DateTimeOffset.UtcNow, Members = members };

    private IObservationReplicationMode LiveMode()
    {
        _identity.ReplicaId.Returns("self");
        _status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Read(_members)));
        var mode = Substitute.For<IObservationReplicationMode>();
        mode.Enabled.Returns(true);
        return mode;
    }

    [Fact]
    public async Task Disabled_observation_replication_does_not_read_membership()
    {
        _identity.ReplicaId.Returns("self");
        var mode = Substitute.For<IObservationReplicationMode>();
        mode.Enabled.Returns(false);
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            mode, Microsoft.Extensions.Options.Options.Create(Options),
            _time,
            ObservationTestTelemetry.Metrics(), _log);

        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);
        await _status.DidNotReceive().ReadAsync(Arg.Any<CancellationToken>());
    }

    private static WorkloadObservationReplicationOptions DerivedOptions => new()
    {
        RedisMaxmemoryBytes = 100 * MiB,
        TotalBudgetPercentOfMaxmemory = 20,
        ReaderMaxReplyBytes = MiB,
        PerStreamBudgetBytes = 100 * MiB,
        InstanceCountCacheSeconds = 10,
    };

    [Theory]
    [InlineData(1, 19)]
    [InlineData(2, 18)]
    [InlineData(3, 17)]
    public async Task The_derived_share_uses_live_membership(int memberCount, int expectedMiB)
    {
        _members = Enumerable.Range(0, memberCount).Select(i => Member(i == 0 ? "self" : $"peer-{i}")).ToArray();
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            LiveMode(), Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);

        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(expectedMiB * MiB);
        await _status.Received(1).ReadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_joining_member_changes_the_share_at_membership_refresh()
    {
        _members = [Member("self")];
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            LiveMode(), Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(19 * MiB);
        provider.Report.ShareBytes.Should().Be(19 * MiB);
        _members = [Member("self"), Member("peer")];
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(19 * MiB);
        provider.Report.ShareBytes.Should().Be(19 * MiB);
        await _status.Received(1).ReadAsync(Arg.Any<CancellationToken>());
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
        await _status.Received(2).ReadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_leaving_member_changes_the_share_at_membership_refresh()
    {
        _members = [Member("self"), Member("peer")];
        var provider = BuildLive();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
        _members = [Member("self")];
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(19 * MiB);
    }

    [Fact]
    public async Task A_membership_read_failure_keeps_the_last_good_share()
    {
        _members = [Member("self"), Member("peer")];
        var provider = BuildLive();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
        _status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns<Task<ClusterStatusRead>>(_ => throw new InvalidOperationException("db down"));
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
    }

    [Theory]
    [InlineData("joining", true)]
    [InlineData("fenced", true)]
    [InlineData("draining", true)]
    [InlineData("active", false)]
    public async Task Only_a_leased_active_member_divides_the_share(string state, bool leaseValid)
    {
        _members = [Member("self"), Member("peer", state, leaseValid)];
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            LiveMode(), Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);

        await RefreshViaShareReadAsync(provider);

        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(19 * MiB);
    }

    [Fact]
    public async Task A_replica_missing_from_membership_still_counts_itself()
    {
        _members = [Member("peer")];
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            LiveMode(), Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
    }

    [Fact]
    public async Task This_replica_alone_is_assumed_until_membership_succeeds()
    {
        var mode = LiveMode();
        _status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns<Task<ClusterStatusRead>>(_ => throw new InvalidOperationException("db down"));
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            mode,
            Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);

        await RefreshViaShareReadAsync(provider);

        provider.Report.ShareBytes.Should().Be(19 * MiB);
    }

    [Fact]
    public async Task Writer_share_reads_complete_while_membership_is_blocked_and_share_one_membership_read()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ClusterStatusRead>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = BuildLive();
        _status.ReadAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { entered.TrySetResult(); return release.Task; });

        provider.GetShareAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await entered.Task.WaitAsync(Bound);
        for (var i = 0; i < 20; i++)
            provider.GetShareAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();

        release.SetException(new InvalidOperationException("db down"));
        await provider.RefreshCompletion.WaitAsync(Bound);
        await _status.Received(1).ReadAsync(Arg.Any<CancellationToken>());
        _calls.Should().Be(1, "reads that arrive while a refresh runs join it");
    }

    [Fact]
    public async Task Share_reads_join_a_direct_refresh_that_is_still_running()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ObservationShareProvider(_ =>
            {
                Interlocked.Increment(ref _calls);
                entered.TrySetResult();
                return release.Task;
            }, Microsoft.Extensions.Options.Options.Create(Options),
            _time,
            ObservationTestTelemetry.Metrics(), _log);

        var direct = provider.RefreshAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Bound);
        for (var i = 0; i < 5; i++) await provider.GetShareAsync(CancellationToken.None);

        release.SetResult(2);
        await direct.WaitAsync(Bound);
        await provider.RefreshCompletion.WaitAsync(Bound);
        _calls.Should().Be(1, "a read that arrives while a refresh runs does not start another");
    }

    [Fact]
    public async Task Share_reads_start_a_refresh_whenever_the_cached_count_is_due()
    {
        var provider = Build();
        _count = 4;

        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB, "the first read answers before any count exists");
        await provider.RefreshCompletion.WaitAsync(Bound);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(4 * MiB);
        _calls.Should().Be(1);

        _count = 2;
        _time.Advance(TimeSpan.FromSeconds(9));
        await RefreshViaShareReadAsync(provider);
        _calls.Should().Be(1, "a cached count is not read again");

        _time.Advance(TimeSpan.FromSeconds(1));
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(4 * MiB, "the due read answers from the cache");
        await provider.RefreshCompletion.WaitAsync(Bound);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(8 * MiB);
        _calls.Should().Be(2);

        _count = 1;
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);
        _calls.Should().Be(3, "every later refresh is triggered, not only the first");
    }

    [Fact]
    public async Task A_cancelled_direct_refresh_does_not_stop_later_share_reads_from_refreshing()
    {
        _members = [Member("self")];
        using var cancelled = new CancellationTokenSource();
        var first = true;
        var provider = BuildLive(ct =>
        {
            if (!first) return Task.FromResult(1L);
            first = false;
            cancelled.Cancel();
            throw new OperationCanceledException(ct);
        });

        Func<Task> refresh = () => provider.RefreshAsync(cancelled.Token);
        await refresh.Should().ThrowAsync<OperationCanceledException>();

        foreach (var (members, expectedMiB) in new[]
        {
            (new[] { Member("self"), Member("peer") }, 18),
            (new[] { Member("self"), Member("peer"), Member("peer-2") }, 17),
        })
        {
            _members = members;
            _time.Advance(TimeSpan.FromSeconds(10));
            await RefreshViaShareReadAsync(provider);
            provider.Report.ShareBytes.Should().Be(expectedMiB * MiB);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_during_a_refresh_ends_it_without_a_warning(bool inMembershipRead)
    {
        using var shutdown = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = BuildLive(inMembershipRead ? null : ct => HangUntilCancelled<long>(entered, ct), shutdown.Token);
        if (inMembershipRead)
            _status.ReadAsync(Arg.Any<CancellationToken>())
                .Returns(ci => HangUntilCancelled<ClusterStatusRead>(entered, ci.Arg<CancellationToken>()));

        await provider.GetShareAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Bound);
        await shutdown.CancelAsync();

        await provider.RefreshCompletion.WaitAsync(Bound);
        _log.Entries.Should().BeEmpty("a stopping host is not an outage");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refresh_that_times_out_is_a_failure_like_any_other(bool inMembershipRead)
    {
        using var probe = new ObservationMeterProbe();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var hang = true;
        _members = [Member("self"), Member("peer")];
        var provider = BuildLive(ct =>
        {
            Interlocked.Increment(ref starts);
            return hang && !inMembershipRead ? HangUntilCancelled<long>(entered, ct) : Task.FromResult(1L);
        }, metrics: probe.Metrics, options: new WorkloadObservationReplicationOptions
        {
            RedisMaxmemoryBytes = 100 * MiB,
            TotalBudgetPercentOfMaxmemory = 20,
            ReaderMaxReplyBytes = MiB,
            PerStreamBudgetBytes = 100 * MiB,
            InstanceCountCacheSeconds = 10,
            MinShareBytes = 100 * MiB,
        });
        if (inMembershipRead)
            _status.ReadAsync(Arg.Any<CancellationToken>())
                .Returns(ci => hang
                    ? HangUntilCancelled<ClusterStatusRead>(entered, ci.Arg<CancellationToken>())
                    : Task.FromResult(Read(_members)));

        await provider.GetShareAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Bound);
        _time.Advance(TimeSpan.FromMilliseconds(DerivedOptions.InstanceCountRefreshTimeoutMilliseconds));
        await provider.RefreshCompletion.WaitAsync(Bound);

        _log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        probe.Collect();
        probe.Latest(ObservationMetrics.ShareBelowMinGauge).Should().ContainSingle().Which.Value.Should().Be(1, "a timed-out refresh still publishes");
        _time.Advance(TimeSpan.FromSeconds(9));
        await RefreshViaShareReadAsync(provider);
        starts.Should().Be(1, "a timed-out refresh waits out the cache period before it is retried");

        hang = false;
        _time.Advance(TimeSpan.FromSeconds(1));
        await RefreshViaShareReadAsync(provider);
        starts.Should().Be(2);
        _log.Entries.Should().HaveCount(2).And.Subject.Last().Level.Should().Be(LogLevel.Information);
        provider.Report.ShareBytes.Should().Be(18 * MiB);
    }

    [Fact]
    public async Task An_outage_is_logged_once_when_it_starts_and_once_when_it_ends()
    {
        var provider = Build();
        _failure = new InvalidOperationException("redis down");

        await provider.RefreshAsync(CancellationToken.None);
        _log.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        await provider.RefreshAsync(CancellationToken.None);
        _log.Entries.Should().HaveCount(1, "a continuing outage is not logged again");

        _failure = null;
        await provider.RefreshAsync(CancellationToken.None);
        _log.Entries.Select(e => e.Level).Should().Equal(LogLevel.Warning, LogLevel.Information);
        await provider.RefreshAsync(CancellationToken.None);
        _log.Entries.Should().HaveCount(2, "recovery is logged once");

        _failure = new InvalidOperationException("redis down again");
        await provider.RefreshAsync(CancellationToken.None);
        _log.Entries.Select(e => e.Level).Should().Equal(LogLevel.Warning, LogLevel.Information, LogLevel.Warning);
    }

    [Fact]
    public async Task Membership_refreshes_converge_over_multiple_rounds()
    {
        _members = [Member("self")];
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L), _status, _identity,
            LiveMode(), Microsoft.Extensions.Options.Options.Create(DerivedOptions),
            _time,
            ObservationTestTelemetry.Metrics(), _log);
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(19 * MiB);
        _members = [Member("self"), Member("peer")];
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(18 * MiB);
        _members = [Member("self"), Member("peer"), Member("peer-2")];
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(17 * MiB);
    }

    [Fact]
    public async Task The_share_is_the_total_divided_by_the_counted_instances()
    {
        _count = 4;
        var provider = Build();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(4 * MiB);
    }

    [Fact]
    public async Task The_share_shrinks_once_the_cached_count_expires()
    {
        var provider = Build();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);

        _count = 4;
        _time.Advance(TimeSpan.FromSeconds(9));
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);

        _time.Advance(TimeSpan.FromSeconds(1));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(4 * MiB);
        _calls.Should().Be(2);
    }

    [Fact]
    public async Task A_failing_count_keeps_the_previous_share_until_the_next_refresh()
    {
        var provider = Build();
        _count = 2;
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(8 * MiB);

        _failure = new InvalidOperationException("redis down");
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(8 * MiB);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(8 * MiB);
        _calls.Should().Be(2, "a failed count is not retried before the cache period passes");

        _failure = null;
        _count = 8;
        _time.Advance(TimeSpan.FromSeconds(10));
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(2 * MiB);
    }

    [Fact]
    public async Task A_count_that_never_succeeded_divides_by_one()
    {
        _failure = new InvalidOperationException("redis down");

        var provider = Build();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);
    }

    [Fact]
    public async Task A_zero_count_divides_by_one()
    {
        _count = 0;

        var provider = Build();
        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(16 * MiB);
    }

    [Fact]
    public async Task The_per_stream_budget_caps_the_share()
    {
        var provider = new ObservationShareProvider(_ => Task.FromResult(1L),
            Microsoft.Extensions.Options.Options.Create(new WorkloadObservationReplicationOptions
            {
                TotalBudgetBytes = 64 * MiB,
                PerStreamBudgetBytes = 8 * MiB,
            }),
            _time, ObservationTestTelemetry.Metrics(), _log);

        await RefreshViaShareReadAsync(provider);
        (await provider.GetShareAsync(CancellationToken.None)).Should().Be(8 * MiB);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        await Build().Invoking(p => p.GetShareAsync(new CancellationToken(true)).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class RecordingLogger : ILogger<ObservationShareProvider>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
