using System;
using System.Linq;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Tests.Plugins;

internal static class SystemAdministratorSeed
{
    public static Guid Add(ReeveDbContext db)
    {
        var adminId = Guid.NewGuid();
        if (!db.Roles.Any(r => r.Id == Role.AdministratorId))
            db.Roles.Add(new Role(Role.AdministratorId, "Administrator", "Full household administration rights.", isSystem: true));
        db.Users.Add(new User(adminId, $"admin-{adminId:N}", "Administrator", null, UserStatus.Active, isBuiltInAdministrator: false));
        db.UserRoles.Add(new UserRole(adminId, Role.AdministratorId, DateTimeOffset.UnixEpoch));
        db.SaveChanges();
        return adminId;
    }
}
