using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.Plugins.Runtime;

public interface ITargetableTypes
{
    Task<IReadOnlySet<string>> ReadAsync(CancellationToken cancellationToken);
}

public sealed class EfTargetableTypes(IServiceScopeFactory scopes) : ITargetableTypes
{
    public async Task<IReadOnlySet<string>> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var installed = await db.PluginInstallations.AsNoTracking().Select(i => i.PluginTypeId)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var withInstances = await db.PluginInstances.AsNoTracking().Select(i => i.PluginTypeId).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var instanceTypes = withInstances.Select(t => t.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return installed.Select(t => t.Trim()).Where(instanceTypes.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

public static class TargetableTypes
{
    public static async Task<bool?> IsTargetableAsync(
        this ITargetableTypes targetable, string pluginTypeId, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            return (await targetable.ReadAsync(cancellationToken).ConfigureAwait(false)).Contains(pluginTypeId.Trim());
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Could not read whether '{PluginTypeId}' has instances.", pluginTypeId);
            return null;
        }
    }

    public const string KindChanged = "kind changed";

    public static CallResult InstancelessKindResult(bool? targetable, string? version) => targetable switch
    {
        true => new CallResult.Failed(KindChanged, version) { RepeatsOnBoot = true },
        null => new CallResult.Failed("could not read whether the type has instances", null),
        false => new CallResult.NotApplicable(),
    };
}
