using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.Persistence;

public sealed class DemoSeed(
    ReeveDbContext dbContext,
    ILogger<DemoSeed> logger,
    IPasswordHasher passwordHasher,
    ISystemClock systemClock)
{
    public static class DemoIds
    {
        public static readonly Guid DemoHomeId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        public static readonly Guid DemoUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    }

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        var now = systemClock.UtcNow;

        var home = await dbContext.Homes.FirstOrDefaultAsync(h => h.Id == DemoIds.DemoHomeId, cancellationToken);
        if (home is null)
        {
            logger.LogInformation("Seeding demo account (Demo Home + demo user).");
            dbContext.Homes.Add(new Home(DemoIds.DemoHomeId, "Demo Home", now));
        }

        await CreateDemoUserAsync(now, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task CreateDemoUserAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await dbContext.Users.AnyAsync(u => u.Email == "demo@example.com", cancellationToken))
        {
            return;
        }

        var demoUser = new User(DemoIds.DemoUserId, "demo", "Demo User", "demo@example.com", UserStatus.Active, false);
        dbContext.Users.Add(demoUser);

        dbContext.LocalCredentials.Add(new LocalCredential(demoUser.Id, passwordHasher.HashPassword("demo123"), false, false, now, now));

        var powerUserRole = await dbContext.Roles.FirstOrDefaultAsync(r => r.Id == SeedIds.PowerUserRoleId, cancellationToken);
        if (powerUserRole is not null)
        {
            demoUser.AssignRole(powerUserRole.Id, now);
        }
    }
}
