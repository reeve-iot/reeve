using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class SystemAdminUserResolverTests : IDisposable
{
    private static readonly Guid Lowest = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Middle = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Highest = Guid.Parse("00000000-0000-0000-0000-000000000003");

    private readonly ReeveDbContext db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    public SystemAdminUserResolverTests()
    {
        db.Roles.Add(new Role(Role.AdministratorId, "Administrator", "Full household administration rights.", isSystem: true));
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    private void Administrator(Guid id, UserStatus status)
    {
        db.Users.Add(new User(id, $"admin-{id:N}", "Administrator", null, status, isBuiltInAdministrator: false));
        db.UserRoles.Add(new UserRole(id, Role.AdministratorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
    }

    [Fact]
    public async Task An_active_administrator_is_taken_before_a_disabled_one_with_a_lower_id()
    {
        Administrator(Lowest, UserStatus.Disabled);
        Administrator(Highest, UserStatus.Active);
        Administrator(Middle, UserStatus.Active);

        (await SystemAdminUserResolver.ResolveAsync(db, CancellationToken.None)).Should().Be(Middle);
    }

    [Fact]
    public async Task Without_an_active_administrator_the_one_with_the_lowest_id_is_taken()
    {
        Administrator(Middle, UserStatus.Pending);
        Administrator(Lowest, UserStatus.Disabled);

        (await SystemAdminUserResolver.ResolveAsync(db, CancellationToken.None)).Should().Be(Lowest);
    }
}
