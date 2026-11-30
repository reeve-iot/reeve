using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class OfficialPublisherKeyMigrationTests
{
    [Fact]
    public async Task A_fresh_database_trusts_the_official_publisher_key()
    {
        await using var db = TestDbContextFactory.Create(nameof(A_fresh_database_trusts_the_official_publisher_key) + Guid.NewGuid());

        await db.Database.MigrateAsync();

        var trusted = await TrustedKeysConfigLoader.LoadAsync(db);
        trusted.Trusted.Should().ContainSingle(k =>
            k.PublicKeyEd25519 == SeedIds.OfficialPublisherPublicKeyEd25519 && k.SignedByIdentifier == SeedIds.OfficialPublisherSignedBy);
        trusted.Revoked.Should().BeEmpty();
    }
}
