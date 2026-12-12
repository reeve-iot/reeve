using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Application.Administration;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Persistence;

public sealed class BuiltInAdministratorGuardInterceptor : ISaveChangesInterceptor
{
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is ReeveDbContext context)
        {
            Guard(context, ids => ReadRows(context, ids));
        }

        return result;
    }

    public async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is ReeveDbContext context)
        {
            await GuardAsync(context, ids => ReadRowsAsync(context, ids, cancellationToken));
        }

        return result;
    }

    private static void Guard(ReeveDbContext context, Func<IReadOnlyCollection<Guid>, Dictionary<Guid, SavedUser>> readRows)
    {
        var changes = Plan(context);
        if (changes.RoleDeleted)
        {
            throw new DeleteRoleNotAllowedException(Role.AdministratorId);
        }

        var rows = changes.UserIds.Count == 0 ? [] : readRows(changes.UserIds);
        Decide(changes, rows);
    }

    private static async Task GuardAsync(
        ReeveDbContext context,
        Func<IReadOnlyCollection<Guid>, Task<Dictionary<Guid, SavedUser>>> readRows)
    {
        var changes = Plan(context);
        if (changes.RoleDeleted)
        {
            throw new DeleteRoleNotAllowedException(Role.AdministratorId);
        }

        var rows = changes.UserIds.Count == 0 ? [] : await readRows(changes.UserIds);
        Decide(changes, rows);
    }

    private static SavePlan Plan(ReeveDbContext context)
    {
        var users = new Dictionary<Guid, List<EntityEntry<User>>>();
        var links = new List<EntityEntry<UserRole>>();
        var userIds = new HashSet<Guid>();
        var roleDeleted = false;

        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is EntityState.Unchanged or EntityState.Detached)
                continue;

            switch (entry.Entity)
            {
                case User user:
                    if (!users.TryGetValue(user.Id, out var entries))
                    {
                        entries = [];
                        users.Add(user.Id, entries);
                    }

                    entries.Add(context.Entry(user));
                    userIds.Add(user.Id);
                    break;
                case UserRole link:
                    links.Add(context.Entry(link));
                    userIds.Add(link.UserId);
                    break;
                case Role role when entry.State == EntityState.Deleted && role.Id == Role.AdministratorId:
                    roleDeleted = true;
                    break;
            }
        }

        return new SavePlan(users, links, userIds, roleDeleted);
    }

    private static void Decide(SavePlan plan, Dictionary<Guid, SavedUser> database)
    {
        foreach (var id in plan.UserIds)
        {
            var stored = database.GetValueOrDefault(id);
            var userEntries = plan.Users.GetValueOrDefault(id) ?? [];
            var survivor = userEntries.LastOrDefault(entry => entry.State is EntityState.Added or EntityState.Modified);
            var deleted = survivor is null && userEntries.Any(entry => entry.State == EntityState.Deleted);
            if (deleted)
            {
                continue;
            }

            Verify(plan, id, stored, survivor);
        }
    }

    private static void Verify(SavePlan plan, Guid id, SavedUser? stored, EntityEntry<User>? survivor)
    {
        var (flagged, status) = ResolveFlagAndStatus(stored, survivor);
        var hasAdministrator = ResolveHasAdministrator(plan, id, stored);

        var flagCleared = stored?.IsBuiltInAdministrator == true && survivor is not null &&
            (survivor.State == EntityState.Added || survivor.Property(user => user.IsBuiltInAdministrator).IsModified) && !flagged;
        var enteredInvalidStatus = flagged && status != UserStatus.Active &&
            (stored is null || !stored.IsBuiltInAdministrator || status != stored.Status);
        var enteredInvalidRoleSet = flagged && !hasAdministrator &&
            (stored is null || !stored.IsBuiltInAdministrator || stored.HasAdministrator);
        if (flagCleared || enteredInvalidStatus || enteredInvalidRoleSet)
        {
            throw new BuiltInAdministratorProtectedException(id,
                "The built-in administrator must remain Active and hold the Administrator role while it exists.");
        }
    }

    private static (bool Flagged, UserStatus Status) ResolveFlagAndStatus(SavedUser? stored, EntityEntry<User>? survivor)
    {
        var flagged = stored?.IsBuiltInAdministrator ?? false;
        var status = stored?.Status ?? UserStatus.Active;
        if (survivor is not null)
        {
            if (survivor.State == EntityState.Added || survivor.Property(user => user.IsBuiltInAdministrator).IsModified)
            {
                flagged = survivor.Property(user => user.IsBuiltInAdministrator).CurrentValue;
            }

            if (survivor.State == EntityState.Added || survivor.Property(user => user.Status).IsModified)
            {
                status = survivor.Property(user => user.Status).CurrentValue;
            }
        }

        return (flagged, status);
    }

    private static bool ResolveHasAdministrator(SavePlan plan, Guid id, SavedUser? stored)
    {
        var hasAdministrator = stored?.HasAdministrator ?? false;
        var adminLinks = plan.Links.Where(entry => entry.Entity.UserId == id &&
            entry.Entity.RoleId == Role.AdministratorId).ToArray();
        if (adminLinks.Any(entry => entry.State == EntityState.Added))
        {
            hasAdministrator = true;
        }
        else if (adminLinks.Any(entry => entry.State == EntityState.Deleted))
        {
            hasAdministrator = false;
        }

        return hasAdministrator;
    }

    private static Dictionary<Guid, SavedUser> ReadRows(ReeveDbContext context, IReadOnlyCollection<Guid> ids) =>
        context.Users.AsNoTracking()
            .Where(user => ids.Contains(user.Id))
            .Select(user => new SavedUser(user.Id, user.Status, user.IsBuiltInAdministrator,
                user.UserRoles.Any(link => link.RoleId == Role.AdministratorId)))
            .ToDictionary(row => row.Id);

    private static async Task<Dictionary<Guid, SavedUser>> ReadRowsAsync(
        ReeveDbContext context,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken) =>
        (await context.Users.AsNoTracking()
            .Where(user => ids.Contains(user.Id))
            .Select(user => new SavedUser(user.Id, user.Status, user.IsBuiltInAdministrator,
                user.UserRoles.Any(link => link.RoleId == Role.AdministratorId)))
            .ToListAsync(cancellationToken)).ToDictionary(row => row.Id);

    private sealed record SavedUser(Guid Id, UserStatus Status, bool IsBuiltInAdministrator, bool HasAdministrator);

    private sealed record SavePlan(
        Dictionary<Guid, List<EntityEntry<User>>> Users,
        List<EntityEntry<UserRole>> Links,
        HashSet<Guid> UserIds,
        bool RoleDeleted);
}
