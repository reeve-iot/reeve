using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class DemoSeedTests
{
    private static DemoSeed CreateSeed(ReeveDbContext dbContext) =>
        new(dbContext, Substitute.For<ILogger<DemoSeed>>(), new Pbkdf2PasswordHasher(), new TestClock(DateTimeOffset.UtcNow));

    [Fact]
    public async Task SeedAsync_creates_demo_home_and_power_user_without_devices()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_creates_demo_home_and_power_user_without_devices), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);

        await CreateSeed(dbContext).SeedAsync();

        var home = await dbContext.Homes.FirstOrDefaultAsync(h => h.Id == DemoSeed.DemoIds.DemoHomeId);
        home.Should().NotBeNull("the demo account home is created");
        home!.Name.Should().Be("Demo Home");

        var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Email == "demo@example.com");
        user.Should().NotBeNull();
        user!.UserName.Should().Be("demo");

        var credential = await dbContext.LocalCredentials.FirstOrDefaultAsync(c => c.UserId == user.Id);
        credential.Should().NotBeNull();
        new Pbkdf2PasswordHasher().VerifyPassword("demo123", credential!.PasswordHash).Should().BeTrue();

        var role = await dbContext.UserRoles.FirstOrDefaultAsync(ur => ur.UserId == user.Id && ur.RoleId == SeedIds.PowerUserRoleId);
        role.Should().NotBeNull("the demo user is a power user");

        (await dbContext.LogicalDevices.CountAsync()).Should().Be(0);
        (await dbContext.Scenes.CountAsync()).Should().Be(0);
        (await dbContext.WorkflowStore().Workflows.CountAsync()).Should().Be(0);
        (await dbContext.UserPreferences.CountAsync(p => p.UserId == user.Id)).Should().Be(0);
    }

    [Fact]
    public async Task SeedAsync_is_idempotent()
    {
        using var dbContext = TestDbContextFactory.Create(nameof(SeedAsync_is_idempotent), ensureCreated: false);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);

        var seed = CreateSeed(dbContext);
        await seed.SeedAsync();
        await seed.SeedAsync();

        (await dbContext.Homes.CountAsync(h => h.Id == DemoSeed.DemoIds.DemoHomeId)).Should().Be(1);
        (await dbContext.Users.CountAsync(u => u.Email == "demo@example.com")).Should().Be(1);
    }
}
