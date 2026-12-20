using System.Diagnostics;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using NpgsqlTypes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.PluginRoll;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.PluginRoll;

[Collection("InfrastructureIntegration")]
[Trait("Category", "perf")]
public sealed class PluginRollTurnsClientCostBenchmark
{
    private const int Warmup = 200;
    private const int Measured = 600;
    private const string Type = "bench";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);

    private const string OldClaim = """
        UPDATE integration.plugin_roll_turns
           SET turn_id = @turn, replica_id = @me, claimed_at_utc = now(), expires_at_utc = now() + @lease,
               released_at_utc = NULL, outcome = NULL, outcome_reason = NULL
         WHERE plugin_type_id = @type AND intent_id = @intent AND target_version = @target
           AND released_at_utc IS NOT NULL AND halted_at_utc IS NULL AND given_up_at_utc IS NULL
        RETURNING turn_id
        """;

    private const string OldRenew = """
        UPDATE integration.plugin_roll_turns SET expires_at_utc = now() + @lease
         WHERE plugin_type_id = @type AND intent_id = @intent AND turn_id = @turn
           AND released_at_utc IS NULL AND expires_at_utc > now() AND now() < claimed_at_utc + @budget
        RETURNING turn_id
        """;

    [PerformanceFact]
    public async Task Per_claim_statements_cost_no_more_through_the_store_than_through_hand_built_ADO()
    {
        var name = Guid.NewGuid().ToString("n");
        await using var admin = await TestDbContextFactory.CreateAsync(name);
        var connectionString =
            $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={admin.Database.GetDbConnection().Database};Username=reeve;Password=reeve;Pooling=true;Command Timeout=120";
        var options = new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options;
        var scopes = Substitute.For<IServiceScopeFactory>();
        scopes.CreateScope().Returns(_ =>
        {
            var scope = Substitute.For<IServiceScope>();
            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(ReeveDbContext)).Returns(_ => new ReeveDbContext(options));
            scope.ServiceProvider.Returns(provider);
            return scope;
        });
        var turns = new PostgresPluginRollTurns(
            scopes,
            Options.Create(new PluginRollOptions { TurnLeaseSeconds = (int)Lease.TotalSeconds, TurnBudgetSeconds = (int)Budget.TotalSeconds }),
            Options.Create(new WorkloadGatewayOptions()));
        var (intent, turn) = (Guid.NewGuid(), Guid.NewGuid());

        Task ResetAsync(bool released) => admin.Database.ExecuteSqlAsync($"""
            INSERT INTO integration.plugin_roll_turns (plugin_type_id, intent_id, turn_id, target_version, replica_id, claimed_at_utc, expires_at_utc, released_at_utc)
            VALUES ({Type}, {intent}, {turn}, 'v1', 'r1', now(), now() + interval '5 minutes', CASE WHEN {released} THEN now() END)
            ON CONFLICT (plugin_type_id) DO UPDATE SET claimed_at_utc = now(), expires_at_utc = now() + interval '5 minutes',
                released_at_utc = CASE WHEN {released} THEN now() END, outcome = NULL, halted_at_utc = NULL, halt_id = NULL, halted_reason = NULL,
                halted_replica_id = NULL, interrupted_turns = 0, turn_id = {turn}
            """);

        async Task<bool> RawAsync(string sql, params NpgsqlParameter[] parameters)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
                command.Parameters.AddRange(parameters);
                return await command.ExecuteScalarAsync() is not null;
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }

        NpgsqlParameter P(string n, NpgsqlDbType t, object v) => new(n, t) { Value = v };
        async Task<bool> SqlAsync(Func<ReeveDbContext, Task<int>> run)
        {
            using var scope = scopes.CreateScope();
            return await run(scope.ServiceProvider.GetRequiredService<ReeveDbContext>()) > 0;
        }

        var cases = new (string Name, bool Released, Func<Task<bool>> Ado, Func<Task<bool>> Sql, Func<Task<bool>> Store)[]
        {
            ("Claim", true,
                () => RawAsync(OldClaim, P("type", NpgsqlDbType.Text, Type), P("intent", NpgsqlDbType.Uuid, intent), P("target", NpgsqlDbType.Text, "v1"),
                    P("me", NpgsqlDbType.Text, "r2"), P("turn", NpgsqlDbType.Uuid, turn), P("lease", NpgsqlDbType.Interval, Lease)),
                () => SqlAsync(db => db.Database.ExecuteSqlAsync($"""
                    UPDATE integration.plugin_roll_turns
                       SET turn_id = {turn}, replica_id = 'r2', claimed_at_utc = now(), expires_at_utc = now() + {Lease},
                           released_at_utc = NULL, outcome = NULL, outcome_reason = NULL
                     WHERE plugin_type_id = {Type} AND intent_id = {intent} AND target_version = 'v1'
                       AND released_at_utc IS NOT NULL AND halted_at_utc IS NULL AND given_up_at_utc IS NULL
                    """)),
                () => turns.ClaimAsync(Type, intent, "v1", "r2", turn, CancellationToken.None)),
            ("Renew", false,
                () => RawAsync(OldRenew, P("type", NpgsqlDbType.Text, Type), P("intent", NpgsqlDbType.Uuid, intent), P("turn", NpgsqlDbType.Uuid, turn),
                    P("lease", NpgsqlDbType.Interval, Lease), P("budget", NpgsqlDbType.Interval, Budget)),
                () => SqlAsync(db => db.Database.ExecuteSqlAsync($"""
                    UPDATE integration.plugin_roll_turns SET expires_at_utc = now() + {Lease}
                     WHERE plugin_type_id = {Type} AND intent_id = {intent} AND turn_id = {turn}
                       AND released_at_utc IS NULL AND expires_at_utc > now() AND now() < claimed_at_utc + {Budget}
                    """)),
                async () => await turns.RenewAsync(Type, intent, turn, CancellationToken.None) == RenewResult.Renewed),
        };

        foreach (var (caseName, released, ado, sql, store) in cases)
        {
            var paths = new[] { ado, sql, store };
            var ticks = new[] { new List<double>(), new List<double>(), new List<double>() };
            var allocated = new long[3];
            for (var i = 0; i < Warmup + Measured; i++)
            {
                foreach (var path in Enumerable.Range(0, 3).OrderBy(p => (p + i) % 3))
                {
                    await ResetAsync(released);
                    var bytes = GC.GetTotalAllocatedBytes(precise: true);
                    var started = Stopwatch.GetTimestamp();
                    (await paths[path]()).Should().BeTrue();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    bytes = GC.GetTotalAllocatedBytes(precise: true) - bytes;
                    if (i < Warmup) continue;
                    ticks[path].Add(elapsed);
                    allocated[path] += bytes;
                }
            }

            double Median(List<double> v) { v.Sort(); return v[v.Count / 2]; }
            var m = ticks.Select(Median).ToArray();
            Console.WriteLine($"{caseName}: ADO {m[0]:F3} ms {allocated[0] / Measured} B/call, ExecuteSql {m[1]:F3} ms {allocated[1] / Measured} B/call, store {m[2]:F3} ms {allocated[2] / Measured} B/call");
            m[2].Should().BeLessThan(m[0] * 1.5 + 0.2, caseName);
            (allocated[2] / Measured).Should().BeLessThan(allocated[0] / Measured * 3 + 4096, caseName);
        }
    }
}
