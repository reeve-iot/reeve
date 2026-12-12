using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Application.Abstractions;
using Reeve.Domain.Alerts;
using Reeve.Infrastructure.Cluster;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cluster;

public sealed class ReplicaIdConflictAlertReconcilerTests
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(45);
    private static readonly OpenAlertRef Alert = new("fingerprint", "cluster.replica_id_conflict",
        new Dictionary<string, string> { ["replicaId"] = "reeve-0" }, null);

    [Fact]
    public async Task It_clears_after_at_most_one_nonce_has_progressed_for_a_full_peer_grace()
    {
        var fixture = new Fixture();
        fixture.Read([("a", 1)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.Read([("a", 2)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(15));
        fixture.Read([("a", 3)]);

        await fixture.ReconcileAsync();

        await fixture.Alerts.Received(1).ClearAsync("fingerprint", Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_clear_that_times_out_is_a_failed_clear_for_the_next_pass_not_the_end_of_the_caller()
    {
        var fixture = new Fixture();
        fixture.Read([("a", 1)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.Read([("a", 2)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(15));
        fixture.Read([("a", 3)]);
        fixture.Alerts.ClearAsync(default!, default, default).ReturnsForAnyArgs(Task.FromException<bool>(new TaskCanceledException("timed out")));

        var pass = () => fixture.ReconcileAsync();

        await pass.Should().NotThrowAsync();
    }

    [Fact]
    public async Task It_clears_when_the_hash_is_empty_or_missing()
    {
        var fixture = new Fixture();
        fixture.Read([]);

        await fixture.ReconcileAsync();

        await fixture.Alerts.Received(1).ClearAsync("fingerprint", Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_second_nonce_that_disappears_restarts_the_at_most_one_grace()
    {
        var fixture = new Fixture();
        var clears = new List<int>();
        (string, long)[][] reads =
        [
            [("a", 0)],
            [("a", 1), ("b", 1)],
            [("a", 2), ("b", 2)],
            [("a", 3)], [("a", 4)], [("a", 5)], [("a", 6)],
        ];
        foreach (var read in reads)
        {
            fixture.Read(read);
            await fixture.ReconcileAsync();
            clears.Add(fixture.ClearCount());
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        clears.Should().Equal(0, 0, 0, 0, 0, 0, 1);
    }

    [Fact]
    public async Task The_at_most_one_grace_counts_from_the_first_pass_that_shows_one_progressing_nonce()
    {
        var fixture = new Fixture();
        var clears = new List<int>();
        (string, long)[][] reads =
        [
            [("a", 0), ("b", 0)],
            [("a", 1), ("b", 1)],
            [("a", 2)], [("a", 3)], [("a", 4)], [("a", 5)], [("a", 6)],
        ];
        foreach (var read in reads)
        {
            fixture.Read(read);
            await fixture.ReconcileAsync();
            clears.Add(fixture.ClearCount());
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        clears.Should().Equal(0, 0, 0, 0, 0, 1, 1);
    }

    [Fact]
    public async Task It_does_not_clear_while_two_nonces_keep_progressing()
    {
        var fixture = new Fixture();
        for (var i = 0; i <= 5; i++)
        {
            fixture.Read([("a", i), ("b", i)]);
            await fixture.ReconcileAsync();
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task The_leader_does_not_clear_two_progressing_claims_with_clock_skew(int skewSeconds)
    {
        var fixture = new Fixture();
        var skew = skewSeconds * 1000L;
        for (var i = 0; i <= 4; i++)
        {
            fixture.Read([("a", skew + i), ("b", i)]);
            await fixture.ReconcileAsync();
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_failed_claim_read_resets_the_at_most_one_grace_evidence()
    {
        var fixture = new Fixture();
        fixture.Read([("a", 1)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.FailReads();
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.RestoreReads();
        fixture.Read([("a", 2)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.Read([("a", 3)]);

        await fixture.ReconcileAsync();

        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_skipped_leader_observation_resets_the_at_most_one_grace_evidence()
    {
        var fixture = new Fixture();
        fixture.Read([("a", 1)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(60));
        fixture.Read([("a", 2)]);

        await fixture.ReconcileAsync();

        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task A_starting_process_does_not_clear_the_shared_alert()
    {
        var fixture = new Fixture();
        fixture.Read([("twin", 1)]);
        var reporter = fixture.Reporter("reeve-0");

        await reporter.CheckAsync(CancellationToken.None);

        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Fact]
    public async Task The_reporter_republishes_a_sustained_conflict_after_the_leader_clears_it()
    {
        var fixture = new Fixture();
        var reporter = fixture.Reporter("reeve-0");
        for (var i = 0; i <= 5; i++)
        {
            fixture.Read([("twin", i)]);
            await reporter.CheckAsync(CancellationToken.None);
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }
        fixture.Read([("twin", 5)]);
        await reporter.CheckAsync(CancellationToken.None);
        fixture.Read([]);
        await reporter.CheckAsync(CancellationToken.None);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(15));
        for (var i = 0; i <= 5; i++)
        {
            fixture.Read([("twin", i)]);
            await reporter.CheckAsync(CancellationToken.None);
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        var expectedFingerprint = AlertFingerprint.Create(AlertKindCatalog.All["cluster.replica_id_conflict"],
            new Dictionary<string, string?> { ["replicaId"] = "reeve-0" });
        var calls = fixture.Alerts.ReceivedCalls().ToArray();
        var raised = calls
            .Where(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.RaiseAsync))
            .Select(call => (AlertRaiseRequest)call.GetArguments()[0]!)
            .ToArray();
        raised.Should().NotBeEmpty().And.OnlyContain(request => request.Fingerprint.Hash == expectedFingerprint.Hash);
        var clear = calls.Single(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.ClearAsync));
        var clearAt = (DateTimeOffset)clear.GetArguments()[1]!;
        raised.Count(request => request.RaisedAtUtc < clearAt).Should().BeGreaterThan(1);
        raised.Count(request => request.RaisedAtUtc > clearAt).Should().BeGreaterThan(1);
        await fixture.Alerts.Received(1).ClearAsync("fingerprint", Arg.Any<DateTimeOffset>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_redis_outage_does_not_raise_or_clear_an_alert()
    {
        var fixture = new Fixture();
        fixture.FailReads();
        var reporter = fixture.Reporter("reeve-0");

        await reporter.CheckAsync(CancellationToken.None);

        await fixture.Alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
        await fixture.Alerts.DidNotReceiveWithAnyArgs().ClearAsync(default!, default, default);
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task Claim_pruning_uses_observed_progress_instead_of_writer_clock_age(int skewSeconds)
    {
        var fixture = new Fixture();
        var reporter = fixture.Reporter("reeve-0");
        var skewedLastSeen = DateTimeOffset.UnixEpoch.AddSeconds(skewSeconds).ToUnixTimeMilliseconds();
        fixture.Read([("twin", skewedLastSeen)]);

        await reporter.CheckAsync(CancellationToken.None);

        fixture.Transaction!.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(ITransaction.HashDeleteAsync));
        fixture.Time.Advance(TimeSpan.FromSeconds(136));
        await reporter.CheckAsync(CancellationToken.None);

        await fixture.Transaction!.Received(1).HashDeleteAsync(Arg.Any<RedisKey>(),
            Arg.Is<RedisValue[]>(fields => fields.Length == 1 && fields[0] == "twin"), Arg.Any<CommandFlags>());
    }

    [Theory]
    [InlineData(-600)]
    [InlineData(600)]
    public async Task A_progressing_claim_with_ten_minute_clock_skew_is_not_pruned(int skewSeconds)
    {
        var fixture = new Fixture();
        var reporter = fixture.Reporter("reeve-0");
        var writerTime = DateTimeOffset.UnixEpoch.AddSeconds(skewSeconds).ToUnixTimeMilliseconds();
        for (var i = 0; i <= 15; i++)
        {
            fixture.Read([("twin", writerTime + i * 10_000L)]);
            await reporter.CheckAsync(CancellationToken.None);
            fixture.Time.Advance(TimeSpan.FromSeconds(10));
        }

        fixture.Transaction!.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(ITransaction.HashDeleteAsync));
    }

    [Fact]
    public async Task A_twin_advancing_for_less_than_peer_grace_raises_nothing()
    {
        var fixture = new Fixture();
        var reporter = fixture.Reporter("reeve-0");
        for (var i = 0; i <= 2; i++)
        {
            fixture.Read([("twin", i)]);
            await reporter.CheckAsync(CancellationToken.None);
            fixture.Time.Advance(TimeSpan.FromSeconds(15));
        }

        await fixture.Alerts.DidNotReceiveWithAnyArgs().RaiseAsync(default!, default, default);
    }

    [Fact]
    public async Task An_unchanged_claim_is_pruned_only_after_three_peer_graces_of_stagnation()
    {
        var fixture = new Fixture();
        var reporter = fixture.Reporter("reeve-0");
        fixture.Read([("twin", 5)]);
        await reporter.CheckAsync(CancellationToken.None);
        fixture.Time.Advance(TimeSpan.FromSeconds(134));
        await reporter.CheckAsync(CancellationToken.None);

        fixture.Transaction!.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(ITransaction.HashDeleteAsync));
        fixture.Time.Advance(TimeSpan.FromSeconds(1));
        await reporter.CheckAsync(CancellationToken.None);

        await fixture.Transaction!.Received(1).HashDeleteAsync(Arg.Any<RedisKey>(),
            Arg.Is<RedisValue[]>(fields => fields.Length == 1 && fields[0] == "twin"), Arg.Any<CommandFlags>());
    }

    [Fact]
    public async Task An_alert_that_closed_elsewhere_loses_its_grace_progress_when_it_reopens()
    {
        var fixture = new Fixture();
        fixture.Read([("a", 1)]);
        await fixture.ReconcileAsync();
        fixture.Time.Advance(TimeSpan.FromSeconds(30));
        fixture.open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([]);
        fixture.Read([("a", 2)]);
        await fixture.ReconcileAsync();
        fixture.open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([Alert]);
        fixture.Time.Advance(TimeSpan.FromSeconds(15));
        fixture.Read([("a", 3)]);

        await fixture.ReconcileAsync();

        fixture.ClearCount().Should().Be(0);
    }

    [Fact]
    public async Task A_failed_open_alert_listing_skips_the_pass_without_failing_the_caller()
    {
        var fixture = new Fixture();
        fixture.open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<OpenAlertRef>>(new InvalidOperationException("db down")));

        var pass = () => fixture.ReconcileAsync();

        await pass.Should().NotThrowAsync();
        fixture.ClearCount().Should().Be(0);
    }

    [Fact]
    public async Task A_cancelled_open_alert_listing_propagates_the_cancellation()
    {
        var fixture = new Fixture();
        using var source = new CancellationTokenSource();
        source.Cancel();
        fixture.open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<IReadOnlyList<OpenAlertRef>>(new OperationCanceledException(source.Token)));

        var pass = () => fixture.Reconciler.ReconcileAsync(source.Token);

        await pass.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_cancelled_claim_read_propagates_the_cancellation()
    {
        var fixture = new Fixture();
        fixture.HangReads();
        using var source = new CancellationTokenSource();

        var pass = fixture.Reconciler.ReconcileAsync(source.Token);
        source.Cancel();

        await ((Func<Task>)(() => pass)).Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class Fixture
    {
        private readonly IDatabase database = Substitute.For<IDatabase>();
        private readonly IConnectionMultiplexer redis = Substitute.For<IConnectionMultiplexer>();
        public readonly IOpenAlertReader open = Substitute.For<IOpenAlertReader>();
        public readonly IAlertRegistry Alerts = Substitute.For<IAlertRegistry>();
        public readonly TestTimeProvider Time = new();
        private readonly ISystemClock clock = Substitute.For<ISystemClock>();
        private long[] readValues = [];
        private string[] readNonces = [];
        private bool readsFail;
        public ITransaction? Transaction { get; private set; }
        private readonly ReplicaIdConflictAlertReconciler reconciler;
        public ReplicaIdConflictAlertReconciler Reconciler => reconciler;

        public Fixture()
        {
            redis.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            open.ListOpenAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns([Alert]);
            clock.UtcNow.Returns(_ => Time.GetUtcNow());
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(_ =>
                readsFail
                    ? throw new InvalidOperationException("Redis unavailable")
                    : readNonces.Select((nonce, index) => new HashEntry(nonce, readValues[index])).ToArray());
            reconciler = new ReplicaIdConflictAlertReconciler(redis, open, Alerts, clock,
                Options.Create(new CoordinationOptions { PeerGrace = Grace }), Time,
                NullLogger<ReplicaIdConflictAlertReconciler>.Instance);
        }

        public void Read((string Nonce, long LastSeen)[] claims)
        {
            readNonces = claims.Select(claim => claim.Nonce).ToArray();
            readValues = claims.Select(claim => claim.LastSeen).ToArray();
        }

        public void HangReads() =>
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(new TaskCompletionSource<HashEntry[]>().Task);

        public void FailReads() => readsFail = true;
        public void RestoreReads() => readsFail = false;

        public Task ReconcileAsync() => reconciler.ReconcileAsync(CancellationToken.None);

        public int ClearCount() => Alerts.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(IAlertRegistry.ClearAsync));

        public ReplicaIdConflictReporter Reporter(string replicaId)
        {
            var identity = Substitute.For<IReplicaIdentity>();
            identity.ReplicaId.Returns(replicaId);
            var transaction = Substitute.For<ITransaction>();
            transaction.ExecuteAsync(Arg.Any<CommandFlags>()).Returns(true);
            transaction.HashDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>()).Returns(1L);
            database.CreateTransaction(Arg.Any<object?>()).Returns(transaction);
            Transaction = transaction;
            return new ReplicaIdConflictReporter(redis, identity, Alerts, clock,
                Options.Create(new CoordinationOptions { PeerGrace = Grace }), Time,
                NullLogger<ReplicaIdConflictReporter>.Instance);
        }

    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(timestamp);
        public void Advance(TimeSpan duration) => timestamp += duration.Ticks;
    }
}
