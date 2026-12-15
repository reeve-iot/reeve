using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolRequestRefusals
{
    public const string PoolIdInvalidCode = "pool_id_invalid";
    public const string PoolNameInvalidCode = "pool_name_invalid";
    public const string RequiredProcessesInvalidCode = "pool_required_processes_invalid";
    public const string PoolExistsCode = "pool_exists";

    public const string PoolNotDeployedCode = "pool_not_deployed";
    public const string PoolUnknownCode = "pool_unknown";
    public const string PoolHasTypesCode = "pool_has_types";
    public const string PoolHostsUnreadableCode = "pool_hosts_unreadable";
    public const string PoolDefaultChangedCode = "pool_default_changed";

    public const int NameMaxLength = 100;

    public static readonly string PoolNameRuleText = $"A pool name is 1 to {NameMaxLength} characters, not blank, and holds no control or invisible formatting characters.";
    public const int NamedTypesMax = 10;

    public static PluginPoolRefusedException PoolIdInvalid() =>
        new(PoolIdInvalidCode, PluginPool.ShapeText);

    public static PluginPoolRefusedException PoolNameInvalid() =>
        new(PoolNameInvalidCode, PoolNameRuleText);

    public static PluginPoolRefusedException RequiredProcessesInvalid() =>
        new(RequiredProcessesInvalidCode, PluginPool.RequiredProcessesRuleText);

    public static PluginPoolRefusedException PoolExists(string poolId) =>
        new(PoolExistsCode, $"The pool '{poolId}' already exists.");

    public static PluginPoolRefusedException PoolNotDeployed(string poolId) =>
        new(PoolNotDeployedCode,
            $"The pool '{poolId}' is not deployed by Reeve, so it has no workload and cannot connect. Deploy a pool, move its "
            + "types there and delete this one.");

    public static PluginPoolRefusedException PoolUnknown(string poolId) =>
        new(PoolUnknownCode, $"The pool '{poolId}' does not exist.");

    public static PluginPoolRefusedException PoolDefaultChanged() =>
        new(PoolDefaultChangedCode, "Another change of the default pool committed first. Reload the pools and try again.");

    public static PluginPoolRefusedException PoolHostsUnreadable() =>
        new(PoolHostsUnreadableCode, "The replicas that host the plugin pools cannot be read now, so this replica cannot say which pools are connected. Try again in a moment.");

    public static PluginPoolRefusedException PoolHasTypes(string poolId, IReadOnlyList<string> sortedTypeIds) =>
        new(PoolHasTypesCode, $"The pool '{poolId}' still holds the installed plugin types {NamedTypes(sortedTypeIds)}. Move them to another pool in Settings > Plugins > Pools, or uninstall them, before deleting it.");

    public static PluginPoolRefusedException PoolAssignedWhileDeleting(string poolId, IReadOnlyList<string> sortedTypeIds)
    {
        var assigned = sortedTypeIds.Count == 0 ? "a plugin type" : $"the plugin types {NamedTypes(sortedTypeIds)}";
        return new(PoolHasTypesCode, $"The pool '{poolId}' was assigned {assigned} while it was being deleted. Delete it again, or move the types to another pool in Settings > Plugins > Pools first.");
    }

    private static string NamedTypes(IReadOnlyList<string> sortedTypeIds)
    {
        var named = string.Join(", ", sortedTypeIds.Take(NamedTypesMax));
        var rest = sortedTypeIds.Count - NamedTypesMax;
        return rest > 0 ? $"{named} and {rest} more" : named;
    }
}
