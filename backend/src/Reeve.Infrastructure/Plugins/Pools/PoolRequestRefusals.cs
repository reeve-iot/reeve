using Reeve.Application.Plugins;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolRequestRefusals
{
    public const string PoolIdInvalidCode = "pool_id_invalid";
    public const string PoolNameInvalidCode = "pool_name_invalid";
    public const string RequiredProcessesInvalidCode = "pool_required_processes_invalid";
    public const string UpdateEmptyCode = "pool_update_empty";
    public const string ReplicasInvalidCode = "pool_replicas_invalid";
    public const string ReplicasUnsupportedCode = "pool_replicas_unsupported";
    public const string PoolExistsCode = "pool_exists";

    public const string PoolNotDeployedCode = "pool_not_deployed";
    public const string PoolUnknownCode = "pool_unknown";
    public const string PoolHasTypesCode = "pool_has_types";
    public const string PoolDefaultChangedCode = "pool_default_changed";
    public const string PoolClusterBusyCode = "pool_cluster_busy";
    public const string PoolDeleteTimedOutCode = "pool_delete_timed_out";
    public const string PoolNotConnectedCode = "pool_not_connected";
    public const string SpreadUnansweredCode = "pool_spread_unanswered";

    public const int NameMaxLength = 100;

    public static readonly string PoolNameRuleText = $"A pool name is 1 to {NameMaxLength} characters, not blank, and holds no control or invisible formatting characters.";
    public const int NamedTypesMax = 10;

    public static PluginPoolRefusedException PoolIdInvalid() =>
        new(PoolIdInvalidCode, PluginPool.ShapeText);

    public static PluginPoolRefusedException PoolNameInvalid() =>
        new(PoolNameInvalidCode, PoolNameRuleText);

    public static PluginPoolRefusedException RequiredProcessesInvalid() =>
        new(RequiredProcessesInvalidCode, PluginPool.RequiredProcessesRuleText);

    public static PluginPoolRefusedException UpdateEmpty() =>
        new(UpdateEmptyCode, "Send requiredProcesses, replicas, or both. Nothing was changed.");

    public static PluginPoolRefusedException ReplicasInvalid() =>
        new(ReplicasInvalidCode, PluginPool.ReplicasRuleText);

    public static PluginPoolRefusedException ReplicasUnsupported(string provider) =>
        new(ReplicasUnsupportedCode,
            $"The workload provider '{provider}' runs one replica of a workload, so a pool runs one replica on it. Leave the replica count at 1, or switch to a provider that runs several replicas.");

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

    public static PluginPoolRefusedException PoolHasTypes(string poolId, IReadOnlyList<string> sortedTypeIds) =>
        new(PoolHasTypesCode, $"The pool '{poolId}' still holds the installed plugin types {NamedTypes(sortedTypeIds)}. Move them to another pool in Extensions > Plugins > Pools, or uninstall them, before deleting it.");

    public static PluginPoolRefusedException PoolAssignedWhileDeleting(string poolId, IReadOnlyList<string> sortedTypeIds)
    {
        var assigned = sortedTypeIds.Count == 0 ? "a plugin type" : $"the plugin types {NamedTypes(sortedTypeIds)}";
        return new(PoolHasTypesCode, $"The pool '{poolId}' was assigned {assigned} while it was being deleted. Delete it again, or move the types to another pool in Extensions > Plugins > Pools first.");
    }

    public static PluginPoolRefusedException PoolClusterBusy(string poolId) =>
        new(PoolClusterBusyCode, $"The silos of the pool '{poolId}' kept changing their membership rows, so the pool was not deleted. Delete it again.");

    public static PluginPoolRefusedException PoolDeleteTimedOut(string poolId, TimeSpan limit) =>
        new(PoolDeleteTimedOutCode, $"The pool '{poolId}' was not deleted within {limit.TotalSeconds:0} seconds. Delete it again: what was removed stays removed.");

    public static PluginPoolRefusedException PoolNotConnected(string poolId) =>
        new(PoolNotConnectedCode,
            $"The pool '{poolId}' is not connected, so nothing was moved. Wait until the pool is connected, then try again.");

    public static PluginPoolRefusedException SpreadUnanswered(string poolId) =>
        new(SpreadUnansweredCode,
            $"The pool '{poolId}' did not answer, so whether any plugin moved is not known. Check the pool, then spread its plugins again.");

    private static string NamedTypes(IReadOnlyList<string> sortedTypeIds)
    {
        var named = string.Join(", ", sortedTypeIds.Take(NamedTypesMax));
        var rest = sortedTypeIds.Count - NamedTypesMax;
        return rest > 0 ? $"{named} and {rest} more" : named;
    }
}
