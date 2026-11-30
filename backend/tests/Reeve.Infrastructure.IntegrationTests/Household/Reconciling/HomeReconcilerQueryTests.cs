using Reeve.Infrastructure.Configuration.Managed;
using System.Data;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Reeve.Application.Configuration;
using Reeve.Cluster;
using Reeve.Infrastructure.Cluster.Generations;
using Reeve.Infrastructure.Household.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Household.Reconciling;

[Collection("InfrastructureIntegration")]
public sealed class HomeReconcilerQueryTests
{
    [Fact]
    public async Task The_primary_home_row_gives_its_fields()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(The_primary_home_row_gives_its_fields)}-{Guid.NewGuid():N}");
        var home = await db.Homes.SingleAsync();
        home.Rename("Chalet");
        home.UpdateLocation(52.2, 21.0, 150);
        home.SetTimeZone("Europe/Warsaw");
        home.SetLocaleAndCurrency("pl-PL", "PLN");
        await db.SaveChangesAsync();

        var state = await ReconcileAsync(db);

        state.Should().Be(new HomeConfig("Chalet", 52.2, 21.0, 150, "Europe/Warsaw", "pl-PL", "PLN"));
    }

    [Fact]
    public async Task A_row_other_than_the_primary_home_is_not_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_row_other_than_the_primary_home_is_not_read)}-{Guid.NewGuid():N}");
        var primary = await db.Homes.SingleAsync();
        var other = new Reeve.Domain.Entities.Home(Guid.NewGuid(), "Cabin", DateTimeOffset.UtcNow);
        other.SetTimeZone("America/New_York");
        db.Homes.Add(other);
        await db.SaveChangesAsync();

        var state = await ReconcileAsync(db);

        state.Name.Should().Be(primary.Name);
        state.TimeZoneId.Should().Be(primary.TimeZoneId);
    }

    [Fact]
    public async Task A_missing_primary_row_gives_the_unset_home()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"{nameof(A_missing_primary_row_gives_the_unset_home)}-{Guid.NewGuid():N}");
        db.Homes.Remove(await db.Homes.SingleAsync());
        await db.SaveChangesAsync();

        var state = await ReconcileAsync(db);

        state.Should().Be(HomeReconciler.Unset);
    }

    private static async Task<HomeConfig> ReconcileAsync(ReeveDbContext source)
    {
        await using var services = ReconcileTestServices.Create();
        await using var connection = new NpgsqlConnection(source.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync();
        }

        var context = new ReconcileContext(
            HomeReconciler.Type, 0, 1, 1, true, null, null, transaction, _ => throw new NotSupportedException());
        var factory = new ReconcileDbContextFactory(Options.Create(new ClusterOptions { ReconcileTimeout = TimeSpan.FromSeconds(30) }), services);
        var reconciler = new HomeReconciler(factory, new HomeConfigProvider(), ManagedFeatureSet.None);
        return (HomeConfig)(await reconciler.ReconcileAsync(context, CancellationToken.None)).State;
    }
}
