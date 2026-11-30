using Reeve.Infrastructure.Cluster.HostWindow;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Reeve.Application.Bootstrap;
using Reeve.Api.Configuration;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Api.IntegrationTests.MultiReplicaTotp;

namespace Reeve.Api.IntegrationTests.Bootstrap;

public sealed class PostgresBootStateTests : IAsyncLifetime
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Outage = TimeSpan.FromSeconds(6);

    private readonly MultiReplicaTotpTestFixture fixture = new();

    public async ValueTask InitializeAsync()
    {
        await fixture.InitializeAsync();
        using var migration = ChildHost.Start(ChildHostEnvironment.MigrationJob(fixture, "postgres-boot-migrate"), ["--migrate-only"]);
        (await migration.WaitForExitAsync(ProcessTimeout)).Should().Be(0, migration.Log);
    }

    public async ValueTask DisposeAsync() => await fixture.DisposeAsync();

    [Fact]
    public async Task Boots_that_outlast_or_outwait_a_postgres_outage_never_engage_safe_mode()
    {
        await using var link = new DatabaseLink(fixture.PostgresConnectionString);
        link.Cut();
        var replicaId = $"postgres-boot-{Guid.NewGuid():N}";
        var contentRoot = Directory.CreateTempSubdirectory("reeve-postgres-boot-").FullName;
        try
        {
            for (var expired = 1; expired <= 2; expired++)
            {
                var shortWait = ChildHostEnvironment.Serving(fixture, replicaId, "00:00:30", maxStartupSeconds: 60, out _);
                shortWait["ConnectionStrings__PrimaryDatabase"] = link.ConnectionString;
                shortWait["Database__StartupWaitSeconds"] = "1";
                using var failing = ChildHost.Start(shortWait, [], contentRoot);
                (await failing.WaitForExitAsync(ProcessTimeout)).Should().Be(75, failing.Log);
                failing.Log.Should().Contain("not counted toward safe mode");
            }

            var environment = ChildHostEnvironment.Serving(fixture, replicaId, "00:00:30", maxStartupSeconds: 60, out var port);
            environment["ConnectionStrings__PrimaryDatabase"] = link.ConnectionString;
            environment["Database__StartupWaitSeconds"] = "60";
            using var serving = ChildHost.Start(environment, [], contentRoot);
            await Task.Delay(Outage);
            serving.HasExited.Should().BeFalse(serving.Log);
            link.Restore();

            (await serving.WaitUntilReadyAsync(port, ProcessTimeout)).Should().BeTrue(serving.Log);
            serving.Log.Should().Contain("Postgres could not be reached");
            serving.Log.Should().NotContain("[safe-mode] Engaged");
        }
        finally
        {
            try { Directory.Delete(contentRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task A_boot_failure_adds_to_the_stored_streak_and_a_successful_boot_resets_it()
    {
        var replicaId = $"postgres-streak-{Guid.NewGuid():N}";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = replicaId,
            ["ConnectionStrings:PrimaryDatabase"] = fixture.PostgresConnectionString,
        }).Build();

        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "first")).Should().Be(1);
        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "second")).Should().Be(2,
            "the count comes from the stored row, not from what a start-up read happened to return");
        (await SafeModeBootstrap.RecordSuccessfulBootAsync(configuration)).Should().BeTrue();
        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "third")).Should().Be(1);

        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "LastSuccessfulBootUtc", "LastFailureReason" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""",
            connection);
        command.Parameters.AddWithValue("id", replicaId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.IsDBNull(0).Should().BeFalse("a failure after a good boot keeps the time of that boot");
        reader.GetString(1).Should().Be("third");
    }

    [Fact]
    public async Task A_refusal_keeps_the_stored_streak_and_records_its_reason_even_when_it_is_long()
    {
        var replicaId = $"postgres-refusal-{Guid.NewGuid():N}";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = replicaId,
            ["ConnectionStrings:PrimaryDatabase"] = fixture.PostgresConnectionString,
        }).Build();

        (await SafeModeBootstrap.RecordRefusalAsync(configuration, "first refusal")).Should().BeTrue("a replica with no row gets one");
        (await StreakAndReasonAsync(replicaId)).Should().Be((0, BootRefusal.ReasonPrefix + "first refusal"));

        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "a real failure")).Should().Be(1);
        (await StreakAndReasonAsync(replicaId)).Reason.Should().NotStartWith(BootRefusal.ReasonPrefix, "a boot failure is not told as a refusal");
        (await SafeModeBootstrap.RecordRefusalAsync(configuration, new string('x', 2000))).Should().BeTrue("the column's width is not the caller's concern");

        var (failures, reason) = await StreakAndReasonAsync(replicaId);
        failures.Should().Be(1, "a refusal never adds to the streak, and never resets it");
        reason.Should().StartWith(BootRefusal.ReasonPrefix + "xxx");
        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "another")).Should().Be(2);
    }

    [Fact]
    public async Task A_boot_failure_with_a_reason_longer_than_its_column_is_still_counted()
    {
        var replicaId = $"postgres-long-failure-{Guid.NewGuid():N}";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["REPLICA_ID"] = replicaId,
            ["ConnectionStrings:PrimaryDatabase"] = fixture.PostgresConnectionString,
        }).Build();

        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "short")).Should().Be(1);
        (await SafeModeBootstrap.RecordBootFailureAsync(configuration, "AggregateException: " + new string('y', 2000))).Should().Be(2,
            "a long exception message is what a broken in-process plugin produces, and it must count toward safe mode");

        (await StreakAndReasonAsync(replicaId)).Reason.Should().StartWith("AggregateException: yyy");
    }

    private async Task<(int Failures, string Reason)> StreakAndReasonAsync(string replicaId)
    {
        await using var connection = new NpgsqlConnection(fixture.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "ConsecutiveFailures", "LastFailureReason" FROM bootstrap.replica_boot_state WHERE "ReplicaId" = @id""", connection);
        command.Parameters.AddWithValue("id", replicaId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.GetInt32(0), reader.GetString(1));
    }
}
