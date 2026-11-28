using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Authentication;

internal static class CheapHashing
{
    public static BackupCodeService BackupCodes(ReeveDbContext dbContext, ISystemClock clock)
        => new(dbContext, clock, Reeve.Infrastructure.Configuration.Managed.DeploymentCapabilities.All, argon2MemoryKiB: 8, argon2Iterations: 1);

    public static Pbkdf2PasswordHasher Passwords() => new(iterationCount: 1_000);
}
