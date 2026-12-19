using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using StoredGrant = (System.Collections.Generic.IReadOnlyCollection<string> Codes, System.Collections.Generic.IReadOnlyCollection<string> DeviceTypes, System.Collections.Generic.IReadOnlyCollection<string> Hosts);

namespace Reeve.Infrastructure.Plugins;

internal sealed record PluginEffectiveGrant(IReadOnlyCollection<string> Codes, PluginDeviceTypeScope DeviceTypes,
    PluginHostScope Hosts)
{
    public static PluginEffectiveGrant AtRequested(PluginManifestPermissions requested) => new(
        requested.Codes.Distinct(StringComparer.Ordinal).ToArray(),
        ScopeOfNames(requested.DeviceTypeNames),
        PluginHostScope.FromTokens(requested.Hosts));

    public static PluginDeviceTypeScope ScopeOfNames(IReadOnlyCollection<string> names)
    {
        var scope = PluginDeviceTypeScope.FromNames(names);
        return scope.IsAllTypes && names.Count > 0 ? PluginDeviceTypeScope.NoTypes : scope;
    }

    public static PluginDeviceTypeScope Clamped(IReadOnlyCollection<string>? stored, IReadOnlyCollection<string> requested)
    {
        var scope = PluginDeviceTypeScope.Clamp(stored, requested);
        return scope.IsAllTypes && ((stored?.Count ?? 0) > 0 || requested.Count > 0) ? PluginDeviceTypeScope.NoTypes : scope;
    }

    public static PluginEffectiveGrant Resolve(Guid repositoryId, PluginManifestPermissions requested, StoredGrant? stored)
    {
        if (stored is null && repositoryId == Reeve.Domain.Entities.PluginGrant.BundledRepositoryId)
            return AtRequested(requested);
        var requestedCodes = new HashSet<string>(requested.Codes, StringComparer.Ordinal);
        return new(
            (stored?.Codes ?? Array.Empty<string>()).Where(requestedCodes.Contains).Distinct(StringComparer.Ordinal).ToArray(),
            Clamped(stored?.DeviceTypes ?? Array.Empty<string>(), requested.DeviceTypeNames),
            PluginHostScope.Clamp(stored?.Hosts ?? Array.Empty<string>(), requested.Hosts));
    }

    public bool Matches(PluginEffectiveGrant other) =>
        Codes.ToHashSet(StringComparer.Ordinal).SetEquals(other.Codes)
        && DeviceTypes.IsAllTypes == other.DeviceTypes.IsAllTypes
        && DeviceTypes.AllowedTypes.ToHashSet().SetEquals(other.DeviceTypes.AllowedTypes)
        && Hosts.AllowAnyHost == other.Hosts.AllowAnyHost
        && Hosts.Tokens.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(other.Hosts.Tokens);
}

internal sealed record PluginGrantSnapshot(string PluginTypeId, Guid RepositoryId,
    PluginManifestPermissions Requested, PluginEffectiveGrant Effective,
    Func<CancellationToken, Task<(Guid RepositoryId, PluginManifestPermissions Requested)>>? ResolveProvisionalAsync = null)
{
    public bool IsProvisional => ResolveProvisionalAsync is not null;
    public static PluginGrantSnapshot? Of(IPluginHostServices host) => (host as PluginHostServices)?.GrantSnapshot;
}

internal readonly record struct RunningPluginGrant(Guid InstanceId, PluginGrantSnapshot Grant);

internal interface IRunningPluginGrants
{
    IReadOnlyList<RunningPluginGrant> RunningGrants();

    bool TryRequestReloadForGrant(Guid instanceId, PluginEffectiveGrant current, out Task<PluginInstanceManager.LaneAnswer> completion);

    void ResetRecoveryBackoffs()
    {
    }
}

internal readonly record struct AlertSubscriberGrant(string SubscriberType, PluginGrantSnapshot Grant, bool Withdrawn);

internal enum AlertSubscriberRebuild
{
    Rebuilt,
    AlreadyMoved,
    Failed,
}

internal interface IAlertSubscriberGrants
{
    IReadOnlyList<AlertSubscriberGrant> SubscriberGrants();

    Task<AlertSubscriberRebuild> RebuildForGrantAsync(AlertSubscriberGrant seen, CancellationToken cancellationToken);
}
