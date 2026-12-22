using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.Configuration.Live;

[Collection("IntegrationTests")]
public sealed class ConfigurationDatabaseTests(ReeveApiFactory factory)
{
    private ConfigurationDatabase Database => factory.Services.GetRequiredService<ConfigurationDatabase>();

    [Fact]
    public async Task One_load_reads_one_moment_through_both_contexts()
    {
        await factory.ResetDatabaseAsync();

        var (before, after, sharesTheTransaction) = await Database.ReadAsync(
            async (read, ct) =>
            {
                var before = await read.Db.Rooms.CountAsync(ct);
                await factory.CreateRoomAsync($"after-the-load-began-{Guid.NewGuid():N}");
                _ = await read.Workflows.Workflows.CountAsync(ct);
                return (before, await read.Db.Rooms.CountAsync(ct), ReferenceEquals(
                    read.Db.Database.CurrentTransaction!.GetDbTransaction(), read.Workflows.Database.CurrentTransaction!.GetDbTransaction()));
            },
            CancellationToken.None);

        after.Should().Be(before);
        sharesTheTransaction.Should().BeTrue();
        (await Database.ReadAsync((read, ct) => read.Db.Rooms.CountAsync(ct), CancellationToken.None)).Should().Be(before + 1);
    }

    [Fact]
    public async Task A_statement_on_the_connection_runs_before_the_moment_the_contexts_read()
    {
        await factory.ResetDatabaseAsync();

        var (before, read) = await Database.ReadAsync(
            async (read, ct) =>
            {
                await using var command = new NpgsqlCommand("SELECT count(*) FROM core.rooms", read.Connection);
                var before = Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
                await factory.CreateRoomAsync($"after-the-statement-{Guid.NewGuid():N}");
                return (before, await read.Db.Rooms.CountAsync(ct));
            },
            CancellationToken.None);

        read.Should().Be(before + 1);
    }

    [Fact]
    public async Task Loads_use_four_connections_of_their_own()
    {
        var pool = new NpgsqlConnectionStringBuilder(await Database.ReadAsync(
            (read, _) => Task.FromResult(read.Connection.ConnectionString), CancellationToken.None));

        pool.MaxPoolSize.Should().Be(4);
        pool.ApplicationName.Should().EndWith("-configuration");
    }

    [Fact]
    public async Task A_load_reads_with_the_model_of_the_application()
    {
        using var scope = factory.Services.CreateScope();
        var model = scope.ServiceProvider.GetRequiredService<ReeveDbContext>().Model;

        (await Database.ReadAsync((read, _) => Task.FromResult(read.Db.Model), CancellationToken.None))
            .Should().BeSameAs(model, "a second model would be built inside the first load's limit");
    }
}
