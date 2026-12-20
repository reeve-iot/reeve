using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Reeve.Infrastructure.IntegrationTests.Cluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.PluginRoll;

[Collection("InfrastructureIntegration")]
public sealed class PostgresPluginRollTurnsTests : PluginRollTurnsContract, IAsyncLifetime
{
    private const int Rounds = 20;
    private readonly string _name = Guid.NewGuid().ToString("n");
    private ReeveDbContext _db = null!;
    private PostgresPluginRollTurns _turns = null!;

    protected override IPluginRollTurns Turns => _turns;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDbContextFactory.CreateAsync(_name);
        _turns = new PostgresPluginRollTurns(
            ClusterTestSupport.ScopeFactoryFor(_db.Database.GetDbConnection().Database),
            Options.Create(new PluginRollOptions
            {
                TurnLeaseSeconds = (int)Lease.TotalSeconds, TurnBudgetSeconds = (int)Budget.TotalSeconds,
            }),
            Options.Create(new WorkloadGatewayOptions { InstallFenceMaxHoldSeconds = (int)MaxHold.TotalSeconds }));
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    protected override Task AgeAsync(string type, TimeSpan by) =>
        _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE integration.plugin_roll_turns
               SET claimed_at_utc = claimed_at_utc - @by, expires_at_utc = expires_at_utc - @by,
                   released_at_utc = released_at_utc - @by
             WHERE plugin_type_id = @type
            """,
            new NpgsqlParameter("by", NpgsqlDbType.Interval) { Value = by },
            new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = type });

    protected override Task PlantFaultWithoutSequenceAsync(string type, string key) =>
        _db.Database.ExecuteSqlRawAsync(
            """
            UPDATE integration.plugin_roll_turns
               SET halted_faults = COALESCE(halted_faults, '{{}}'::jsonb)
                   || jsonb_build_object(@key, jsonb_build_object('count', 1, 'reason', 'corrupt', 'replicaId', 'r9'))
             WHERE plugin_type_id = @type
            """,
            new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = key },
            new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = type });

    [Fact]
    public async Task Ages_liveness_halts_and_the_fence_bound_are_the_databases_clock()
    {
        var before = await DatabaseNowAsync();
        await Turns.AdoptAsync(Type, Guid.NewGuid(), V, null, CancellationToken.None);
        var intent = (await RowAsync()).IntentId;
        await Turns.ClaimAsync(Type, intent, V, "r1", Guid.NewGuid(), CancellationToken.None);
        var after = await DatabaseNowAsync();

        var row = await RowAsync();
        var read = await DatabaseNowAsync();

        row.ExpiresAtUtc.Should().BeOnOrAfter(before + Lease).And.BeOnOrBefore(after + Lease);
        row.FenceBoundUtc.Should().Be(row.ExpiresAtUtc + MaxHold);
        row.Age.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero).And.BeLessThanOrEqualTo(read - before);
        row.Live.Should().BeTrue();
    }

    [Fact]
    public async Task Two_concurrent_claims_yield_one_winner()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var type = $"race-claims-{round}";
            var intent = Guid.NewGuid();
            await Turns.AdoptAsync(type, intent, V, null, CancellationToken.None);
            var (t1, t2) = (Guid.NewGuid(), Guid.NewGuid());

            var (first, second) = await RaceAsync(
                type,
                () => Turns.ClaimAsync(type, intent, V, "r1", t1, CancellationToken.None),
                () => Turns.ClaimAsync(type, intent, V, "r2", t2, CancellationToken.None));

            (first ^ second).Should().BeTrue("exactly one claim wins, round {0}", round);
            (await RowAsync(type)).TurnId.Should().Be(first ? t1 : t2);
        }
    }

    [Fact]
    public async Task A_retry_racing_a_claim_leaves_exactly_one_effect()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var type = $"race-retry-{round}";
            var intent = Guid.NewGuid();
            var halt = await HaltedAsync(type, intent);
            var turn = Guid.NewGuid();

            var (retried, claimed) = await RaceAsync(
                type,
                () => Turns.RetryAsync(type, intent, halt, "alice", CancellationToken.None),
                () => Turns.ClaimAsync(type, intent, V, "r2", turn, CancellationToken.None));

            retried.Should().BeTrue("a claim never changes the halt the retry names, round {0}", round);
            var row = await RowAsync(type);
            row.Halted.Should().BeFalse();
            row.RetriedAtUtc.Should().NotBeNull();
            if (claimed)
            {
                (row.TurnId, row.Live).Should().Be((turn, true), "a claim that won ran after the retry, round {0}", round);
            }
            else
            {
                (row.Released, row.Outcome).Should().Be((true, "retried"), "the halted row refused the claim, round {0}", round);
            }
        }
    }

    [Fact]
    public async Task A_give_up_racing_a_claim_leaves_exactly_one_effect()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var type = $"race-give-up-{round}";
            var intent = Guid.NewGuid();
            await Turns.AdoptAsync(type, intent, V, null, CancellationToken.None);
            var turn = Guid.NewGuid();

            var (gaveUp, claimed) = await RaceAsync(
                type,
                () => Turns.GiveUpAsync(type, intent, "bob", CancellationToken.None),
                () => Turns.ClaimAsync(type, intent, V, "r1", turn, CancellationToken.None));

            (gaveUp ^ claimed).Should().BeTrue("the second re-tests the row the first committed, round {0}", round);
            var row = await RowAsync(type);
            row.GivenUp.Should().Be(gaveUp);
            row.Live.Should().Be(claimed);
        }
    }

    [Fact]
    public async Task A_fault_write_that_adds_a_key_racing_a_retry_leaves_one_effect()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var type = $"race-faults-{round}";
            var intent = Guid.NewGuid();
            var halt = await HaltedAsync(type, intent);
            var added = Guid.NewGuid();

            var (written, retried) = await RaceAsync(
                type,
                () => Turns.RecordFaultsAsync(
                    type, intent, halt, new Dictionary<string, RollFaultEntry> { ["k1"] = Fault(1) }, added, "r2 failed", "r2",
                    CancellationToken.None),
                () => Turns.RetryAsync(type, intent, halt, "alice", CancellationToken.None));

            ((written is not null) ^ retried).Should().BeTrue("both compare the same halt id, round {0}", round);
            var row = await RowAsync(type);
            if (retried)
            {
                (row.Halted, row.Acknowledged.ContainsKey("k1")).Should().Be((false, false));
            }
            else
            {
                (row.HaltId, row.HaltedFaults.ContainsKey("k1")).Should().Be(((Guid?)added, true));
            }
        }
    }

    private async Task<Guid> HaltedAsync(string type, Guid intent)
    {
        await Turns.AdoptAsync(type, intent, V, null, CancellationToken.None);
        var turn = Guid.NewGuid();
        await Turns.ClaimAsync(type, intent, V, "r1", turn, CancellationToken.None);
        var halt = Guid.NewGuid();
        await Turns.ReleaseAsync(type, intent, turn, "r1", TurnOutcome.Failed, "boom", halt, CancellationToken.None);
        return halt;
    }

    private async Task<(T1, T2)> RaceAsync<T1, T2>(string type, Func<Task<T1>> first, Func<Task<T2>> second)
    {
        var connection = TestDbContextFactory.ConnectionStringForTestDatabase(_name);
        await using var gate = new NpgsqlConnection(connection);
        await gate.OpenAsync();
        await using var transaction = await gate.BeginTransactionAsync();
        await using (var lockRow = new NpgsqlCommand(
                         "SELECT 1 FROM integration.plugin_roll_turns WHERE plugin_type_id = @type FOR UPDATE", gate, transaction))
        {
            lockRow.Parameters.AddWithValue("type", type);
            await lockRow.ExecuteScalarAsync();
        }

        var a = Task.Run(first);
        var b = Task.Run(second);
        await using var watch = new NpgsqlConnection(connection);
        await watch.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (await WaitingOnLocksAsync(watch) + (a.IsCompleted ? 1 : 0) + (b.IsCompleted ? 1 : 0) < 2)
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "both statements should reach the row");
            await Task.Delay(5);
        }

        await transaction.CommitAsync();
        return (await a, await b);
    }

    private static async Task<long> WaitingOnLocksAsync(NpgsqlConnection watch)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", watch);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<DateTimeOffset> DatabaseNowAsync()
    {
        await using var command = new NpgsqlCommand("SELECT now()", (NpgsqlConnection)_db.Database.GetDbConnection());
        await _db.Database.OpenConnectionAsync();
        try
        {
            var now = (DateTime)(await command.ExecuteScalarAsync())!;
            return new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc));
        }
        finally
        {
            await _db.Database.CloseConnectionAsync();
        }
    }
}
