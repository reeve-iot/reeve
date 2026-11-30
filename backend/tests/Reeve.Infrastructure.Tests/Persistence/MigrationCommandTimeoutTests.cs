using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class MigrationCommandTimeoutTests
{
    private static ReeveReadDbContext Context() => new(
        new DbContextOptionsBuilder<ReeveReadDbContext>()
            .UseNpgsql("Host=localhost;Database=reeve;Username=u;Password=p", npgsql => npgsql.CommandTimeout(30))
            .Options);

    [Fact]
    public async Task A_migration_step_runs_without_a_command_timeout_and_the_configured_one_returns_afterwards()
    {
        await using var context = Context();
        int? during = null;

        await ReeveDatabaseInitializer.WithoutCommandTimeoutAsync(context, () =>
        {
            during = context.Database.GetCommandTimeout();
            return Task.CompletedTask;
        });

        during.Should().Be(0, "a migration rebuilding an index on a large hypertable may run for minutes");
        context.Database.GetCommandTimeout().Should().Be(30);
    }

    [Fact]
    public async Task A_failed_migration_step_still_restores_the_configured_command_timeout()
    {
        await using var context = Context();

        var failing = () => ReeveDatabaseInitializer.WithoutCommandTimeoutAsync(context,
            () => Task.FromException(new InvalidOperationException("migration failed")));

        await failing.Should().ThrowAsync<InvalidOperationException>();
        context.Database.GetCommandTimeout().Should().Be(30);
    }
}
