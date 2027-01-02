using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Alerts.Following;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Abstractions;
using Reeve.Application.Dashboard;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Dashboard;

public sealed class DashboardService(ReeveDbContext dbContext, IBusinessEvents events, ISystemClock systemClock) : IDashboardService
{
    private readonly ReeveDbContext dbContext = dbContext;
    private readonly ISystemClock systemClock = systemClock;

    private static async Task<UserDashboardResponse[]> WithMissingAsync(ReeveDbContext db, IReadOnlyCollection<UserDashboardResponse> dashboards, CancellationToken ct)
    {
        var missing = await MissingReferenceReader.ForDashboardsAsync(db, dashboards.Select(d => (d.Id, (string?)d.DefinitionJson)), ct);
        return dashboards.Select(d => d with { MissingReferences = missing[d.Id].Select(item => item.ToResponse()).ToArray() }).ToArray();
    }

    private static async Task<SharedDashboardResponse[]> WithMissingAsync(ReeveDbContext db, IReadOnlyCollection<SharedDashboardResponse> dashboards, CancellationToken ct)
    {
        var missing = await MissingReferenceReader.ForDashboardsAsync(db, dashboards.Select(d => (d.Id, (string?)d.DefinitionJson)), ct);
        return dashboards.Select(d => d with { MissingReferences = missing[d.Id].Select(item => item.ToResponse()).ToArray() }).ToArray();
    }

    public async Task<IReadOnlyCollection<UserDashboardResponse>> GetUserDashboardsAsync(Guid userId, CancellationToken ct = default)
    {
        var dashboards = await dbContext.UserDashboards
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .OrderBy(d => d.SortOrder)
            .Select(d => new UserDashboardResponse(d.Id, d.Name, d.DefinitionJson, d.SortOrder, d.UpdatedAtUtc))
            .ToListAsync(ct);
        return await WithMissingAsync(dbContext, dashboards, ct);
    }

    public async Task<UserDashboardResponse> CreateUserDashboardAsync(Guid userId, CreateUserDashboardRequest request, CancellationToken ct = default)
    {
        DashboardUrlSchemeValidator.ValidateDefinitionJson(request.DefinitionJson);

        var maxSortOrder = await GetMaxSortOrderAsync(userId, ct);

        var dashboard = new UserDashboard(Guid.NewGuid(), userId, request.Name, request.DefinitionJson, maxSortOrder + 1, systemClock.UtcNow);
        dbContext.UserDashboards.Add(dashboard);
        await dbContext.SaveChangesAsync(ct);

        return (await WithMissingAsync(dbContext, [new UserDashboardResponse(dashboard.Id, dashboard.Name, dashboard.DefinitionJson, dashboard.SortOrder, dashboard.UpdatedAtUtc)], ct))[0];
    }

    public async Task<UserDashboardResponse> UpdateUserDashboardAsync(Guid userId, Guid dashboardId, UpdateUserDashboardRequest request, CancellationToken ct = default)
    {
        var dashboard = await dbContext.UserDashboards.FindAsync([dashboardId], ct)
            ?? throw new DashboardNotFoundException(dashboardId);

        if (dashboard.UserId != userId)
        {
            throw new DashboardAccessDeniedException(dashboardId);
        }

        DashboardUrlSchemeValidator.ValidateDefinitionJson(request.DefinitionJson);

        dashboard.Update(request.Name, request.DefinitionJson, request.SortOrder, systemClock.UtcNow);
        await dbContext.SaveChangesAsync(ct);

        return (await WithMissingAsync(dbContext, [new UserDashboardResponse(dashboard.Id, dashboard.Name, dashboard.DefinitionJson, dashboard.SortOrder, dashboard.UpdatedAtUtc)], ct))[0];
    }

    public async Task DeleteUserDashboardAsync(Guid userId, Guid dashboardId, CancellationToken ct = default)
    {
        var dashboard = await dbContext.UserDashboards.FindAsync([dashboardId], ct)
            ?? throw new DashboardNotFoundException(dashboardId);

        if (dashboard.UserId != userId)
        {
            throw new DashboardAccessDeniedException(dashboardId);
        }

        dbContext.UserDashboards.Remove(dashboard);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<SharedDashboardResponse> PublishUserDashboardAsync(Guid userId, Guid dashboardId, CancellationToken ct = default)
    {
        var personalDashboard = await dbContext.UserDashboards.FindAsync([dashboardId], ct)
            ?? throw new DashboardNotFoundException(dashboardId);

        if (personalDashboard.UserId != userId)
        {
            throw new DashboardAccessDeniedException(dashboardId);
        }

        DashboardUrlSchemeValidator.ValidateDefinitionJson(personalDashboard.DefinitionJson);

        var sharedDashboard = new SharedDashboard(
            Guid.NewGuid(),
            personalDashboard.Name,
            personalDashboard.DefinitionJson,
            false,
            systemClock.UtcNow);

        dbContext.SharedDashboards.Add(sharedDashboard);
        await SaveNotingReferencesAsync(sharedDashboard.Id, ct);

        return (await WithMissingAsync(dbContext, [new SharedDashboardResponse(sharedDashboard.Id, sharedDashboard.Name, sharedDashboard.IsDefault,
            sharedDashboard.DefinitionJson, sharedDashboard.UpdatedAtUtc)], ct))[0];
    }

    public async Task<IReadOnlyCollection<SharedDashboardResponse>> GetSharedDashboardsAsync(CancellationToken ct = default)
    {
        var dashboards = await dbContext.SharedDashboards
            .AsNoTracking()
            .OrderBy(d => d.Name)
            .Select(d => new SharedDashboardResponse(d.Id, d.Name, d.IsDefault, d.DefinitionJson, d.UpdatedAtUtc))
            .ToListAsync(ct);
        return await WithMissingAsync(dbContext, dashboards, ct);
    }

    public async Task<SharedDashboardResponse> CreateSharedDashboardAsync(CreateSharedDashboardRequest request, CancellationToken ct = default)
    {
        DashboardUrlSchemeValidator.ValidateDefinitionJson(request.DefinitionJson);

        var dashboard = new SharedDashboard(Guid.NewGuid(), request.Name, request.DefinitionJson, false, systemClock.UtcNow);
        dbContext.SharedDashboards.Add(dashboard);
        await SaveNotingReferencesAsync(dashboard.Id, ct);

        return (await WithMissingAsync(dbContext, [new SharedDashboardResponse(dashboard.Id, dashboard.Name, dashboard.IsDefault, dashboard.DefinitionJson, dashboard.UpdatedAtUtc)], ct))[0];
    }

    public async Task<SharedDashboardResponse> UpdateSharedDashboardAsync(Guid dashboardId, UpdateSharedDashboardRequest request, CancellationToken ct = default)
    {
        var dashboard = await dbContext.SharedDashboards.FindAsync([dashboardId], ct)
            ?? throw new DashboardNotFoundException(dashboardId);

        DashboardUrlSchemeValidator.ValidateDefinitionJson(request.DefinitionJson);

        var previousName = dashboard.Name;
        var previousDefinition = dashboard.DefinitionJson;
        dashboard.Update(request.Name, request.DefinitionJson, systemClock.UtcNow);
        if (dashboard.Name != previousName)
        {
            events.Raise(dbContext, new ObjectRenamed(HomeObjectKind.Dashboard, dashboard.Id));
        }

        if (dashboard.DefinitionJson == previousDefinition)
        {
            await dbContext.SaveChangesAsync(ct);
        }
        else
        {
            await SaveNotingReferencesAsync(dashboard.Id, ct);
        }

        return (await WithMissingAsync(dbContext, [new SharedDashboardResponse(dashboard.Id, dashboard.Name, dashboard.IsDefault, dashboard.DefinitionJson, dashboard.UpdatedAtUtc)], ct))[0];
    }

    public async Task DeleteSharedDashboardAsync(Guid dashboardId, CancellationToken ct = default)
    {
        var dashboard = await dbContext.SharedDashboards.FindAsync([dashboardId], ct)
            ?? throw new DashboardNotFoundException(dashboardId);

        dbContext.SharedDashboards.Remove(dashboard);
        events.Raise(dbContext, new ObjectRemoved(HomeObjectKind.Dashboard, [dashboardId]));
        await dbContext.SaveChangesAsync(ct);
    }

    private async Task SaveNotingReferencesAsync(Guid sharedDashboardId, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        await MissingReferenceNotes.NoteAsync(dbContext, null, events, HomeObjectKind.Dashboard, [sharedDashboardId],
            systemClock.UtcNow, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task SetDefaultSharedDashboardAsync(Guid? dashboardId, CancellationToken ct = default)
    {
        if (dashboardId is { } id && !await dbContext.SharedDashboards.AnyAsync(d => d.Id == id, ct))
        {
            throw new DashboardNotFoundException(id);
        }

        await dbContext.SharedDashboards
            .Where(d => d.IsDefault || d.Id == dashboardId)
            .ExecuteUpdateAsync(update => update.SetProperty(d => d.IsDefault, d => d.Id == dashboardId), ct);
    }

    public async Task<IReadOnlyCollection<UserTabEntryResponse>> GetTabConfigAsync(Guid userId, bool includeShared, CancellationToken ct = default)
    {
        var personal = await dbContext.UserDashboards
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .Select(d => new UserTabEntryResponse(d.Id, DashboardType.Personal, d.SortOrder))
            .ToListAsync(ct);

        if (!includeShared)
        {
            return personal.OrderBy(t => t.SortOrder).ToList();
        }

        var pinned = await dbContext.UserPinnedDashboards
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => new UserTabEntryResponse(p.SharedDashboardId, DashboardType.Shared, p.SortOrder))
            .ToListAsync(ct);

        var all = personal.Concat(pinned).OrderBy(t => t.SortOrder).ToList();

        if (all.Count == 0)
        {
            var defaultShared = await dbContext.SharedDashboards.AsNoTracking().FirstOrDefaultAsync(d => d.IsDefault, ct);
            if (defaultShared != null)
            {
                var entry = new UserPinnedDashboard(userId, defaultShared.Id, 0);
                dbContext.UserPinnedDashboards.Add(entry);
                await dbContext.SaveChangesAsync(ct);

                return [new UserTabEntryResponse(defaultShared.Id, DashboardType.Shared, 0)];
            }
        }

        return all;
    }

    public async Task UpdateTabConfigAsync(Guid userId, UpdateTabConfigRequest request, CancellationToken ct = default)
    {
        var personalIds = request.Tabs
            .Where(t => t.DashboardType == DashboardType.Personal)
            .ToDictionary(t => t.DashboardId, t => t.SortOrder);

        var personalDashboards = await dbContext.UserDashboards
            .Where(d => d.UserId == userId && personalIds.Keys.Contains(d.Id))
            .ToListAsync(ct);

        foreach (var dashboard in personalDashboards.Where(d => d.SortOrder != personalIds[d.Id]))
        {
            dashboard.Update(dashboard.Name, dashboard.DefinitionJson, personalIds[dashboard.Id], systemClock.UtcNow);
        }

        var pinnedIds = request.Tabs
            .Where(t => t.DashboardType == DashboardType.Shared)
            .ToDictionary(t => t.DashboardId, t => t.SortOrder);

        var pinnedDashboards = await dbContext.UserPinnedDashboards
            .Where(p => p.UserId == userId && pinnedIds.Keys.Contains(p.SharedDashboardId))
            .ToListAsync(ct);

        foreach (var pinned in pinnedDashboards)
        {
            pinned.SetSortOrder(pinnedIds[pinned.SharedDashboardId]);
        }

        await dbContext.SaveChangesAsync(ct);
    }

    public async Task PinSharedDashboardAsync(Guid userId, PinSharedDashboardRequest request, CancellationToken ct = default)
    {
        var exists = await dbContext.SharedDashboards.AsNoTracking().AnyAsync(d => d.Id == request.SharedDashboardId, ct);
        if (!exists)
        {
            throw new DashboardNotFoundException(request.SharedDashboardId);
        }

        var alreadyPinned = await dbContext.UserPinnedDashboards.AsNoTracking().AnyAsync(p => p.UserId == userId && p.SharedDashboardId == request.SharedDashboardId, ct);
        if (alreadyPinned)
        {
            return;
        }

        var maxSortOrder = await GetMaxSortOrderAsync(userId, ct);
        var entry = new UserPinnedDashboard(userId, request.SharedDashboardId, maxSortOrder + 1);
        dbContext.UserPinnedDashboards.Add(entry);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task UnpinSharedDashboardAsync(Guid userId, Guid sharedDashboardId, CancellationToken ct = default)
    {
        var entry = await dbContext.UserPinnedDashboards.FindAsync([userId, sharedDashboardId], ct);
        if (entry != null)
        {
            dbContext.UserPinnedDashboards.Remove(entry);
            await dbContext.SaveChangesAsync(ct);
        }
    }

    private async Task<int> GetMaxSortOrderAsync(Guid userId, CancellationToken ct)
    {
        var maxPersonal = await dbContext.UserDashboards
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .Select(d => (int?)d.SortOrder)
            .MaxAsync(ct) ?? -1;

        var maxPinned = await dbContext.UserPinnedDashboards
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .Select(p => (int?)p.SortOrder)
            .MaxAsync(ct) ?? -1;

        return Math.Max(maxPersonal, maxPinned);
    }
}
