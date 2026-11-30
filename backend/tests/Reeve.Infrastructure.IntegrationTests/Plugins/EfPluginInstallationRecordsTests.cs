using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class EfPluginInstallationRecordsTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Every_row_of_every_type_is_read()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var matter = Installation(db, "acme.matter", "1.4.2");
        var zwave = Installation(db, "acme.zwave", "2.0.0");
        var matterFromAnotherRepository = Installation(db, "acme.matter", "1.5.0");
        await db.SaveChangesAsync();

        var rows = await Read(db);

        rows.Select(r => (r.Id, r.RepositoryId, r.PluginTypeId, r.InstalledVersion)).Should().BeEquivalentTo(
        [
            (matter.Id, matter.RepositoryId, "acme.matter", "1.4.2"),
            (zwave.Id, zwave.RepositoryId, "acme.zwave", "2.0.0"),
            (matterFromAnotherRepository.Id, matterFromAnotherRepository.RepositoryId, "acme.matter", "1.5.0"),
        ]);
    }

    [Fact]
    public async Task A_stored_type_id_comes_back_as_stored_padding_and_case_included()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var padded = Installation(db, "acme.matter", "1.0.0");
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync(
            $"""UPDATE integration.plugin_installations SET "PluginTypeId" = '  ACME.Matter ' WHERE "Id" = {padded.Id}""");

        var rows = await Read(db);

        rows.Should().ContainSingle().Which.PluginTypeId.Should().Be("  ACME.Matter ",
            "the readers fold case and padding themselves, and a read that trimmed or filtered would make that match for them");
        PluginInstallationPrecedence.Pick(rows, "acme.matter").Should().NotBeNull();
        PluginOrphanArtifactBootReporter.InstalledTypeIds(rows).Should().Contain("acme.matter");
    }

    [Fact]
    public async Task The_rows_are_read_untracked()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Installation(db, "acme.matter", "1.0.0");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rows = await Read(db);

        rows.Should().ContainSingle();
        db.ChangeTracker.Entries().Should().BeEmpty(
            "a tracked read on a shared scope would serve the next caller the rows as this one saw them");
    }

    [Fact]
    public async Task An_empty_table_reads_as_empty()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        (await Read(db)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_cancelled_read_throws_OperationCanceledException()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        Installation(db, "acme.matter", "1.0.0");
        await db.SaveChangesAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var read = () => new EfPluginInstallationRecords(ScopeFactoryForTests.Handing(db)).ReadAllAsync(cts.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static Task<IReadOnlyList<PluginInstallation>> Read(ReeveDbContext db) =>
        new EfPluginInstallationRecords(ScopeFactoryForTests.Handing(db)).ReadAllAsync(CancellationToken.None);

    private static PluginInstallation Installation(ReeveDbContext db, string typeId, string version)
    {
        var installation = new PluginInstallation(Guid.NewGuid(), typeId, version, Guid.NewGuid(), Now);
        db.PluginInstallations.Add(installation);
        return installation;
    }
}
