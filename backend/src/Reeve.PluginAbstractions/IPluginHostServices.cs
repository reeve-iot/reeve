using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Repairs;

namespace Reeve.PluginAbstractions;

/// <summary>Property-light root facade handed to a plugin: baseline members, the granted-set query, and
/// the sub-facade bag accessor. A gated capability (via TryGet) is absent (null/false) when its permission isn't granted. The real implementation exposes no root IServiceProvider or raw IDataProtectionProvider/IHttpClientFactory.</summary>
public interface IPluginHostServices
{
    IPluginAuditSink AuditSink { get; }
    IDeviceEventSink DeviceEvents { get; }
    IMemoryCache Cache { get; }
    ILogger Logger { get; }
    IPluginIssueRegistry IssueRegistry { get; }
    IPluginDataProtector DataProtector { get; }
    string ReplicaId { get; }

    /// <summary>Immutable defensive copy of the effective (granted ∩ requested) permission codes.</summary>
    IReadOnlyCollection<string> GrantedPermissions { get; }

    /// <summary>Immutable copy of the effective granted device-type names (canonical PascalCase), or an
    /// IsAllTypes sentinel scope when the grant means "all types".</summary>
    PluginDeviceTypeScope GrantedDeviceTypes { get; }

    /// <summary>Returns the gated sub-facade T if (and only if) its mapped permission code is in the
    /// granted set; otherwise null. Never throws for an ungranted capability.</summary>
    T? TryGet<T>() where T : class;

    /// <summary>Convenience: true iff <see cref="TryGet{T}"/> would return non-null.</summary>
    bool Has<T>() where T : class => TryGet<T>() is not null;
}

internal static class HostProcessIdentity
{
    public static readonly string ReplicaId = $"{Environment.MachineName}-{Guid.NewGuid():N}";
}
