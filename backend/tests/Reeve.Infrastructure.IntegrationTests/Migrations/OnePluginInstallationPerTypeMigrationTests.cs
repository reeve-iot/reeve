using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class OnePluginInstallationPerTypeMigrationTests
{
    private const string BeforeMigration = "20270101101214_StoreMeterHours";

    private static readonly DateTimeOffset Installed = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly Guid LowRepository = new("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid HighRepository = new("00000000-0000-0000-0000-0000000000b2");
    private static readonly Guid PendingRepository = new("00000000-0000-0000-0000-0000000000c3");

    [Fact]
    public async Task The_newest_record_of_a_type_stays_and_the_grants_of_the_removed_sources_go()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(The_newest_record_of_a_type_stays_and_the_grants_of_the_removed_sources_go), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration, cancellation);
        Record(LowRepository, "switched", Installed);
        Record(HighRepository, "switched", Installed.AddHours(1));
        Record(HighRepository, "tied", Installed);
        Record(LowRepository, "tied", Installed);
        Record(HighRepository, "single", Installed);
        Grant(LowRepository, "switched");
        Grant(HighRepository, "switched");
        Grant(PendingRepository, "switched");
        Grant(PluginGrant.BundledRepositoryId, "switched");
        Grant(LowRepository, "tied");
        Grant(HighRepository, "tied");
        Grant(LowRepository, "single");
        await db.SaveChangesAsync(cancellation);

        await db.Database.MigrateAsync(cancellation);

        db.ChangeTracker.Clear();
        var records = await db.PluginInstallations.AsNoTracking()
            .Select(row => new { row.PluginTypeId, row.RepositoryId })
            .ToListAsync(cancellation);
        records.Should().BeEquivalentTo(
        [
            new { PluginTypeId = "switched", RepositoryId = HighRepository },
            new { PluginTypeId = "tied", RepositoryId = LowRepository },
            new { PluginTypeId = "single", RepositoryId = HighRepository },
        ]);
        var grants = await db.PluginGrants.AsNoTracking()
            .Select(row => new { row.PluginTypeId, row.RepositoryId })
            .ToListAsync(cancellation);
        grants.Should().BeEquivalentTo(
        [
            new { PluginTypeId = "switched", RepositoryId = HighRepository },
            new { PluginTypeId = "switched", RepositoryId = PendingRepository },
            new { PluginTypeId = "switched", RepositoryId = PluginGrant.BundledRepositoryId },
            new { PluginTypeId = "tied", RepositoryId = LowRepository },
            new { PluginTypeId = "single", RepositoryId = LowRepository },
        ]);

        void Record(Guid repositoryId, string typeId, DateTimeOffset updated) =>
            db.PluginInstallations.Add(new PluginInstallation(repositoryId, typeId, "1.0.0", Guid.NewGuid(), updated));

        void Grant(Guid repositoryId, string typeId) =>
            db.PluginGrants.Add(new PluginGrant(repositoryId, typeId, [], [], [], Installed));
    }
}
