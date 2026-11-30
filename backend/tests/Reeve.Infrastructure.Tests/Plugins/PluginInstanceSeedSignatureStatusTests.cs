using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceSeedSignatureStatusTests
{
    private static ReeveDbContext CreateInMemoryContext() =>
        new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

    [Fact]
    public void EnsureCreated_with_PluginInstance_seed_succeeds_and_has_SignatureStatus_Unknown()
    {
        using var ctx = CreateInMemoryContext();

        ctx.Database.EnsureCreated();

        var seedRow = ctx.PluginInstances
            .AsNoTracking()
            .Single(p => p.Id == SeedIds.SystemPluginInstanceId);

        seedRow.SignatureStatus.Should().Be(SignatureStatus.Unknown,
            because: "the HasData seed literal must set SignatureStatus = SignatureStatus.Unknown (0)");
    }

    [Fact]
    public void EnsureCreated_PluginInstance_seed_has_VerifyingPublicKeyEd25519_null()
    {
        using var ctx = CreateInMemoryContext();
        ctx.Database.EnsureCreated();

        var seedRow = ctx.PluginInstances
            .AsNoTracking()
            .Single(p => p.Id == SeedIds.SystemPluginInstanceId);

        seedRow.VerifyingPublicKeyEd25519.Should().BeNull(
            because: "the permanent System plugin instance is unsigned; VerifyingPublicKeyEd25519 must be null");
    }
}
