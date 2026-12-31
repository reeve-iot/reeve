using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using ReeveWorkflow.Core.Expressions;
using ReeveWorkflow.EntityFrameworkCore.PostgreSql;

namespace Reeve.Infrastructure.Devices.ModelChanges;

internal sealed record DroppedSceneAction(Guid ActionId, Guid SceneId, string CapabilityKey);

internal static class DeviceReferenceMoves
{
    public static async Task<IReadOnlyList<DroppedSceneAction>> MoveSceneActionsAsync(ReeveDbContext db, Guid fromDeviceId, Guid toDeviceId,
        Func<string, string?> mapKey, CancellationToken cancellationToken)
    {
        var dropped = new List<DroppedSceneAction>();
        var keys = await db.SceneDeviceActions.AsNoTracking().Where(action => action.LogicalDeviceId == fromDeviceId)
            .Select(action => action.CapabilityKey).Distinct().OrderBy(key => key).ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in keys)
        {
            if (mapKey(key) is not { } mapped) continue;
            Expression<Func<SceneDeviceAction, bool>> colliding = action => action.LogicalDeviceId == fromDeviceId && action.CapabilityKey == key
                && db.SceneDeviceActions.Any(own => own.SceneId == action.SceneId && own.LogicalDeviceId == toDeviceId && own.CapabilityKey == mapped);
            dropped.AddRange(await db.SceneDeviceActions.AsNoTracking().Where(colliding).OrderBy(action => action.Id)
                .Select(action => new DroppedSceneAction(action.Id, action.SceneId, mapped)).ToListAsync(cancellationToken).ConfigureAwait(false));
            await db.SceneDeviceActions.Where(colliding).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await db.SceneDeviceActions.Where(action => action.LogicalDeviceId == fromDeviceId && action.CapabilityKey == key)
                .ExecuteUpdateAsync(update => update.SetProperty(action => action.LogicalDeviceId, toDeviceId)
                    .SetProperty(action => action.CapabilityKey, mapped), cancellationToken).ConfigureAwait(false);
        }
        return dropped;
    }

    public static async Task RewriteDashboardsAsync(ReeveDbContext db, Guid fromDeviceId, Func<string, string?> rewrite, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pattern = $"%{fromDeviceId:D}%";
        foreach (var dashboard in await db.UserDashboards.AsNoTracking()
                     .Where(item => EF.Functions.ILike(PostgresJsonFunctions.ToText(item.DefinitionJson), pattern))
                     .Select(item => new { item.Id, item.DefinitionJson }).ToListAsync(cancellationToken).ConfigureAwait(false))
            if (rewrite(dashboard.DefinitionJson) is { } rewritten)
                await db.UserDashboards.Where(item => item.Id == dashboard.Id && item.DefinitionJson == dashboard.DefinitionJson)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.DefinitionJson, rewritten).SetProperty(item => item.UpdatedAtUtc, now),
                        cancellationToken).ConfigureAwait(false);
        foreach (var dashboard in await db.SharedDashboards.AsNoTracking()
                     .Where(item => EF.Functions.ILike(PostgresJsonFunctions.ToText(item.DefinitionJson), pattern))
                     .Select(item => new { item.Id, item.DefinitionJson }).ToListAsync(cancellationToken).ConfigureAwait(false))
            if (rewrite(dashboard.DefinitionJson) is { } rewritten)
                await db.SharedDashboards.Where(item => item.Id == dashboard.Id && item.DefinitionJson == dashboard.DefinitionJson)
                    .ExecuteUpdateAsync(update => update.SetProperty(item => item.DefinitionJson, rewritten).SetProperty(item => item.UpdatedAtUtc, now),
                        cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<CollapseHelperRef>> MoveAttachedHelpersAsync(ReeveDbContext db, Guid fromDeviceId,
        Guid toDeviceId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (move, stay) = await ChooseAttachedAsync(db, fromDeviceId, toDeviceId, cancellationToken).ConfigureAwait(false);
        await LockHelpersAsync(db, move, cancellationToken).ConfigureAwait(false);
        await ReattachAsync(db, move, fromDeviceId, toDeviceId, now, cancellationToken).ConfigureAwait(false);
        return stay;
    }

    public static async Task<IReadOnlyList<CollapseHelperRef>> MoveHelpersAsync(ReeveDbContext db, Guid fromDeviceId, Guid toDeviceId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (move, stay) = await ChooseAttachedAsync(db, fromDeviceId, toDeviceId, cancellationToken).ConfigureAwait(false);
        var readers = await ReadersByIdAsync(db, fromDeviceId, cancellationToken).ConfigureAwait(false);
        await LockHelpersAsync(db, move.Union(readers).ToArray(), cancellationToken).ConfigureAwait(false);
        await ReattachAsync(db, move, fromDeviceId, toDeviceId, now, cancellationToken).ConfigureAwait(false);
        foreach (var helperId in readers)
            await RewriteDeviceIdAsync(db, helperId, fromDeviceId, toDeviceId, now, cancellationToken).ConfigureAwait(false);
        return stay;
    }

    private static async Task<(IReadOnlyList<Guid> Move, IReadOnlyList<CollapseHelperRef> Stay)> ChooseAttachedAsync(ReeveDbContext db,
        Guid fromDeviceId, Guid toDeviceId, CancellationToken cancellationToken)
    {
        var onTarget = (await db.Helpers.AsNoTracking().Where(helper => helper.AttachedToLogicalDeviceId == toDeviceId).Select(helper => helper.Name)
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        var attached = (await db.Helpers.AsNoTracking().Where(helper => helper.AttachedToLogicalDeviceId == fromDeviceId)
            .Select(helper => new { helper.Id, helper.Name }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(helper => new CollapseHelperRef(helper.Id, helper.Name)).ToList();
        var (move, stay) = CollapseHelperMoves.Choose(attached, onTarget);
        return (move.Select(helper => helper.Id).ToList(), stay);
    }

    private static async Task LockHelpersAsync(ReeveDbContext db, IReadOnlyList<Guid> helperIds, CancellationToken cancellationToken)
    {
        if (helperIds.Count == 0) return;
        var locked = helperIds.ToArray();
        await db.Database.ExecuteSqlAsync(
            $"""SELECT 1 FROM automation.helpers WHERE "Id" = ANY({locked}) ORDER BY "Id" FOR NO KEY UPDATE""",
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReattachAsync(ReeveDbContext db, IReadOnlyList<Guid> helperIds, Guid fromDeviceId, Guid toDeviceId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (helperIds.Count == 0) return;
        await db.Helpers.Where(helper => helperIds.Contains(helper.Id) && helper.AttachedToLogicalDeviceId == fromDeviceId)
            .ExecuteUpdateAsync(update => update.SetProperty(helper => helper.AttachedToLogicalDeviceId, toDeviceId)
                .SetProperty(helper => helper.UpdatedAtUtc, now), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<Guid>> ReadersByIdAsync(ReeveDbContext db, Guid deviceId, CancellationToken cancellationToken)
    {
        var pattern = $"device%:{deviceId:N}%";
        return await db.HelperExpressionDependencies.AsNoTracking()
            .Where(dependency => EF.Functions.ILike(dependency.DependencyKey, pattern))
            .Select(dependency => dependency.HelperId).Distinct().OrderBy(id => id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task RewriteDeviceIdAsync(ReeveDbContext db, Guid helperId, Guid fromDeviceId, Guid toDeviceId, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var body = await db.Helpers.AsNoTracking().Where(helper => helper.Id == helperId).Select(helper => helper.ExpressionBody)
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (body is null) return;

        var rewritten = HelperExpressionIds.ReplaceDevice(body, fromDeviceId, toDeviceId);
        await db.Helpers.Where(helper => helper.Id == helperId)
            .ExecuteUpdateAsync(update => update.SetProperty(helper => helper.ExpressionBody, rewritten)
                .SetProperty(helper => helper.UpdatedAtUtc, now), cancellationToken).ConfigureAwait(false);

        var keys = ExpressionDependencyWalker.Instance.DependenciesFromSource(rewritten);
        var stored = await db.HelperExpressionDependencies.AsNoTracking().Where(dependency => dependency.HelperId == helperId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var gone = stored.Where(dependency => !keys.Contains(dependency.DependencyKey)).ToList();
        var missing = keys.Except(stored.Select(dependency => dependency.DependencyKey), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToList();
        foreach (var (dependency, key) in gone.Zip(missing))
            await db.HelperExpressionDependencies.Where(row => row.Id == dependency.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DependencyKey, key), cancellationToken).ConfigureAwait(false);
        var surplus = gone.Skip(missing.Count).Select(dependency => dependency.Id).ToList();
        if (surplus.Count > 0)
            await db.HelperExpressionDependencies.Where(row => surplus.Contains(row.Id))
                .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}
