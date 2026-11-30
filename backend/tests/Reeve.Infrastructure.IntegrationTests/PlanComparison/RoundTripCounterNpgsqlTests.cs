using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Reeve.Domain.Entities;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.PlanComparison;

[Collection("InfrastructureIntegration")]
public sealed class RoundTripCounterNpgsqlTests
{
    [Fact]
    public async Task A_command_a_batch_and_a_save_are_one_round_trip_each_and_other_traffic_is_not_counted()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var connectionString = db.Database.GetConnectionString()!;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        var command = await RoundTripCounter.MeasureAsync(async () =>
        {
            await using var cmd = new NpgsqlCommand("SELECT 1", connection);
            await cmd.ExecuteScalarAsync();
        });
        var batch = await RoundTripCounter.MeasureAsync(async () =>
        {
            await using var b = new NpgsqlBatch(connection)
            {
                BatchCommands = { new NpgsqlBatchCommand("SELECT 1"), new NpgsqlBatchCommand("SELECT 2"), new NpgsqlBatchCommand("SELECT 3") },
            };
            await b.ExecuteNonQueryAsync();
        });
        var save = await RoundTripCounter.MeasureAsync(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                var id = Guid.NewGuid();
                db.Users.Add(new User(id, $"user_{id:N}", "Test User", null, UserStatus.Active, false));
            }
            await db.SaveChangesAsync();
        });

        command.Should().HaveCount(1);
        batch.Should().HaveCount(1);
        save.Should().HaveCount(1);

        await using var background = new NpgsqlConnection(connectionString);
        await background.OpenAsync();
        using var stop = new CancellationTokenSource();
        var polls = 0;
        var poller = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await using var cmd = new NpgsqlCommand("SELECT 42", background);
                await cmd.ExecuteScalarAsync();
                Interlocked.Increment(ref polls);
            }
        });
        var pollsBefore = Volatile.Read(ref polls);

        var measured = await RoundTripCounter.MeasureAsync(async () =>
        {
            while (Volatile.Read(ref polls) < pollsBefore + 5)
                await Task.Delay(1);
            await using var cmd = new NpgsqlCommand("SELECT 1", connection);
            await cmd.ExecuteScalarAsync();
        });
        await stop.CancelAsync();
        await poller;

        measured.Should().HaveCount(1);
    }
}
