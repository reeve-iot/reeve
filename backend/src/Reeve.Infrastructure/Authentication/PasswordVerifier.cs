using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Authentication;

public sealed class PasswordVerifier(ReeveDbContext dbContext, IPasswordHasher passwordHasher) : IPasswordVerifier
{
    private const string DummyPasswordHash = PasswordHashTimingFiller.DummyPasswordHash;

    private readonly ReeveDbContext dbContext = dbContext;
    private readonly IPasswordHasher passwordHasher = passwordHasher;

    public async Task<bool> VerifyAsync(Guid userId, string password, CancellationToken cancellationToken = default)
    {
        var user = await dbContext.Users
            .Include(entity => entity.LocalCredential)
            .SingleOrDefaultAsync(entity => entity.Id == userId, cancellationToken);

        var storedHash = user?.LocalCredential?.PasswordHash ?? DummyPasswordHash;

        var matches = !string.IsNullOrWhiteSpace(password)
            && passwordHasher.VerifyPassword(password, storedHash);

        return matches && user?.LocalCredential is not null;
    }
}
