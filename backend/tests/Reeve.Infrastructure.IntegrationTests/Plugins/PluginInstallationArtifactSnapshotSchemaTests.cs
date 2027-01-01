using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstallationArtifactSnapshotSchemaTests
{
    private const string AddColumnsSql = """
        ALTER TABLE integration.plugin_installations ADD "ArtifactManifestJson" text;
        ALTER TABLE integration.plugin_installations ADD "ArtifactSha256" character varying(64);
        """;

    private const string DropColumnsSql = """
        ALTER TABLE integration.plugin_installations DROP COLUMN "ArtifactManifestJson";
        ALTER TABLE integration.plugin_installations DROP COLUMN "ArtifactSha256";
        """;

    [Fact]
    public async Task A_row_without_a_snapshot_survives_the_migration_holding_neither_column()
    {
        await using var db = TestDbContextFactory.Create(
            nameof(A_row_without_a_snapshot_survives_the_migration_holding_neither_column));
        await db.Database.ExecuteSqlRawAsync(DropColumnsSql);

        var existingId = Guid.NewGuid();
        var repositoryId = Guid.NewGuid();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO integration.plugin_installations
                ("Id", "RepositoryId", "PluginTypeId", "InstalledVersion", "InstalledByUserId",
                 "InstalledUtc", "UpdatedAtUtc", "SignatureStatus")
            VALUES ({existingId}, {repositoryId}, 'existing-plugin', '1.4.2',
                    '00000000-0000-0000-0000-000000000000'::uuid, now(), now(), 0);
            """));

        await db.Database.ExecuteSqlRawAsync(AddColumnsSql);

        db.ChangeTracker.Clear();
        var record = await db.PluginInstallations.AsNoTracking().SingleAsync(row => row.Id == existingId);
        record.InstalledVersion.Should().Be("1.4.2", "the migration adds columns and must rewrite nothing");
        record.ArtifactSha256.Should().BeNull();
        record.ArtifactManifestJson.Should().BeNull();
    }

    [Fact]
    public async Task Both_columns_are_nullable_and_typed_as_the_model_declares()
    {
        await using var db = TestDbContextFactory.Create(
            nameof(Both_columns_are_nullable_and_typed_as_the_model_declares));

        var columns = await db.Database.SqlQueryRaw<ColumnShape>("""
            SELECT column_name AS "Name", is_nullable AS "IsNullable", data_type AS "DataType",
                   character_maximum_length AS "MaxLength"
            FROM information_schema.columns
            WHERE table_schema = 'integration' AND table_name = 'plugin_installations'
              AND column_name IN ('ArtifactSha256', 'ArtifactManifestJson')
            ORDER BY column_name;
            """).ToListAsync();

        columns.Should().HaveCount(2, "the migration is what puts them there");
        columns.Should().NotBeEmpty().And.AllSatisfy(column => column.IsNullable.Should().Be("YES"));
        var digest = columns.Single(column => column.Name == "ArtifactSha256");
        digest.DataType.Should().Be("character varying");
        digest.MaxLength.Should().Be(64, "a bare lowercase sha256 is exactly 64 hex characters");
        columns.Single(column => column.Name == "ArtifactManifestJson").DataType.Should().Be("text");
    }

    [Fact]
    public async Task A_record_written_with_a_snapshot_reads_both_columns_back()
    {
        await using var db = TestDbContextFactory.Create(
            nameof(A_record_written_with_a_snapshot_reads_both_columns_back));
        const string digest = "aa11bb22cc33dd44ee55ff6677889900aabbccddeeff00112233445566778899";
        var manifestJson = $$"""{"pluginTypeId":"my-plugin","version":"1.4.2","sha256":"{{digest}}"}""";

        var record = new PluginInstallation(
            Guid.NewGuid(), "my-plugin", "1.4.2", Guid.NewGuid(), DateTimeOffset.UnixEpoch);
        record.SetArtifactSnapshot(digest, manifestJson);
        db.PluginInstallations.Add(record);
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var stored = await db.PluginInstallations.AsNoTracking().SingleAsync(row => row.Id == record.Id);
        stored.ArtifactSha256.Should().Be(digest);
        stored.ArtifactManifestJson.Should().Be(manifestJson);
    }

    private sealed record ColumnShape(string Name, string IsNullable, string DataType, int? MaxLength);
}
