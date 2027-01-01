using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class PluginSignaturesMlDsa65MigrationTests
{
    private const string BeforeMigration = "20261122162242_FamilyMemberRoleDescriptionUsesScenes";
    private const string TestedMigration = "20261208134154_PluginSignaturesMlDsa65";
    private const string OfficialEd25519Key = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";
    private const string OtherEd25519Key = "QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVphYmNkZWY=";
    private const string SystemUser = "0ff1c1a1-0000-4000-8000-0000000000b1";
    private const int Unsigned = 2;
    private const int VerificationFailed = 3;

    private readonly Guid operatorKey = Guid.NewGuid();
    private readonly Guid officialRepository = Guid.NewGuid();
    private readonly Guid otherRepository = Guid.NewGuid();
    private readonly Guid proposalRepository = Guid.NewGuid();
    private readonly Guid verifiedInstallation = Guid.NewGuid();
    private readonly Guid unsignedInstallation = Guid.NewGuid();
    private readonly Guid verifiedInstance = Guid.NewGuid();

    [Fact]
    public async Task Migrating_a_database_with_ed25519_data_retires_what_cannot_verify_and_keeps_what_still_can()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Migrating_a_database_with_ed25519_data_retires_what_cannot_verify_and_keeps_what_still_can),
            ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(BeforeMigration);
        await SeedEd25519DataAsync(db);

        await db.GetInfrastructure().GetRequiredService<IMigrator>().MigrateAsync(TestedMigration);

        (await Strings(db, "SELECT \"PublicKeyMlDsa65\" AS \"Value\" FROM integration.trusted_signing_keys"))
            .Should().ContainSingle().Which.Should().Be(SeedIds.OfficialPublisherPublicKeyMlDsa65);
        (await Ints(db, $"SELECT \"SignatureStatus\" AS \"Value\" FROM integration.plugin_installations WHERE \"Id\" = '{verifiedInstallation}'"))
            .Should().Equal(VerificationFailed);
        (await Ints(db, $"SELECT \"StagedSignatureStatus\" AS \"Value\" FROM integration.plugin_installations WHERE \"Id\" = '{verifiedInstallation}'"))
            .Should().Equal(VerificationFailed);
        (await Ints(db, $"SELECT \"SignatureStatus\" AS \"Value\" FROM integration.plugin_instances WHERE \"Id\" = '{verifiedInstance}'"))
            .Should().Equal(VerificationFailed);
        (await Strings(db, $"SELECT COALESCE(\"VerifyingPublicKeyMlDsa65\", 'none') AS \"Value\" FROM integration.plugin_installations WHERE \"Id\" = '{verifiedInstallation}'"))
            .Should().Equal("none");
        (await Ints(db, $"SELECT \"SignatureStatus\" AS \"Value\" FROM integration.plugin_installations WHERE \"Id\" = '{unsignedInstallation}'"))
            .Should().Equal(Unsigned);
        (await Strings(db, $"SELECT COALESCE(\"PublicKeyMlDsa65\", 'none') AS \"Value\" FROM integration.plugin_repositories WHERE \"Id\" = '{officialRepository}'"))
            .Should().Equal("none");
        (await Strings(db, $"SELECT COALESCE(\"PublicKeyMlDsa65\", 'none') AS \"Value\" FROM integration.plugin_repositories WHERE \"Id\" = '{otherRepository}'"))
            .Should().Equal(OtherEd25519Key);
        (await Strings(db, $"SELECT concat_ws('|', \"ProposedPublicKeyMlDsa65\", \"ProposedSignedByIdentifier\", \"ProposedAtUtc\"::text) AS \"Value\" FROM integration.plugin_repositories WHERE \"Id\" = '{proposalRepository}'"))
            .Should().Equal("");
    }

    private async Task SeedEd25519DataAsync(ReeveDbContext db)
    {
        var systemUser = Guid.Parse(SystemUser);
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.trusted_signing_keys ("Id", "PublicKeyEd25519", "SignedByIdentifier", "TrustedByUserId", "TrustedAtUtc")
            VALUES ({operatorKey}, {OtherEd25519Key}, 'operator', {systemUser}, now());
            """));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.plugin_repositories ("Id", "Slug", "DisplayName", "IsEnabled", "Provider", "CreatedByUserId", "CreatedAtUtc", "PublicKeyEd25519") VALUES
            ({officialRepository}, 'org/official-pinned', 'Official pinned', true, 0, {systemUser}, now(), {OfficialEd25519Key}),
            ({otherRepository}, 'org/other-pinned', 'Other pinned', true, 0, {systemUser}, now(), {OtherEd25519Key});
            """));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.plugin_repositories ("Id", "Slug", "DisplayName", "IsEnabled", "Provider", "CreatedByUserId", "CreatedAtUtc",
                "ProposedPublicKeyEd25519", "ProposedSignedByIdentifier", "ProposedAtUtc")
            VALUES ({proposalRepository}, 'org/proposed', 'Proposed', true, 0, {systemUser}, now(), {OtherEd25519Key}, 'publisher', now());
            """));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.plugin_installations ("Id", "RepositoryId", "PluginTypeId", "InstalledVersion", "InstalledByUserId", "InstalledUtc", "UpdatedAtUtc",
                "SignatureStatus", "VerifyingPublicKeyEd25519", "StagedSignatureVersion", "StagedSignatureStatus", "StagedVerifyingPublicKeyEd25519") VALUES
            ({verifiedInstallation}, {officialRepository}, 'verified.plugin', '1.0.0', {systemUser}, now(), now(), 1, {OtherEd25519Key}, '1.0.0', 1, {OtherEd25519Key}),
            ({unsignedInstallation}, {otherRepository}, 'unsigned.plugin', '1.0.0', {systemUser}, now(), now(), 2, NULL, NULL, 0, NULL);
            """));
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO integration.plugin_instances ("Id", "PluginTypeId", "DisplayName", "IsEnabled", "CreatedAtUtc", "UpdatedAtUtc", "SignatureStatus", "VerifyingPublicKeyEd25519")
            VALUES ({verifiedInstance}, 'verified.plugin', 'Verified', true, now(), now(), 1, {OtherEd25519Key});
            """));
    }

    private static Task<List<string>> Strings(ReeveDbContext db, string sql) => db.Database.SqlQueryRaw<string>(sql).ToListAsync();

    private static Task<List<int>> Ints(ReeveDbContext db, string sql) => db.Database.SqlQueryRaw<int>(sql).ToListAsync();
}
