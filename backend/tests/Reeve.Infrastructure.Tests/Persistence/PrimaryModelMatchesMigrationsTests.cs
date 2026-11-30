using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Persistence;

public sealed class PrimaryModelMatchesMigrationsTests
{
    [Fact]
    public void The_primary_model_matches_the_migrations_on_disk()
    {
        using var context = BuildPrimaryContext();

        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    private static ReeveDbContext BuildPrimaryContext() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(ModelOnlyConnection)
            .Options);

    private const string ModelOnlyConnection =
        "Host=model-only;Database=model-only;Username=model-only;Password=model-only";
}
