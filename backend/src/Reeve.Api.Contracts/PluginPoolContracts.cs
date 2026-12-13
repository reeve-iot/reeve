using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>A plugin pool as the operator sees it. <c>Connected</c> is whether a replica of the pool is attached now;
/// for a pool the backend launches, whether its process is published, that is, running. <c>ReplicaId</c> is the id of
/// the pool process attached and <c>Build</c> is the backend's build, which a connected pool shares by the exact match
/// of the handshake; both are absent while no replica is attached. <c>Since</c> is the time the pool connected (for a
/// launched pool, started running), or the time its last session ended, and is absent only for a pool that has not
/// connected since the backend started. <c>Types</c> lists the plugin types placed in the pool, each with its
/// instances. <c>IsDefault</c> marks the pool that new installs of a native plugin type go to when the install names
/// none; at most one pool is the default, and a type already placed keeps its pool whatever the default becomes.
/// <c>RequiredProcesses</c> is 1 when the pool
/// counts as away while no process of it is connected, and 0 when its absence raises no alert on a clustered backend. On a clustered backend
/// a pool that connects is hosted by one replica: <c>HostReplicaId</c> is that replica's id and is absent when no
/// replica hosts the pool, and for a pool the backend launches; <c>Connected</c>, <c>Since</c>, <c>ReplicaId</c> and
/// <c>Build</c> describe the host's session, and each instance's <c>RunningPoolId</c> is what the host reports.</summary>
public sealed record PluginPoolResponse(
    string Id,
    string Name,
    bool ConnectsFromOutside,
    bool Connected,
    DateTimeOffset? Since,
    Guid? ReplicaId,
    string? Build,
    IReadOnlyList<PluginPoolTypeResponse>? Types = null,
    int RequiredProcesses = 1,
    string? HostReplicaId = null,
    bool IsDefault = false);

/// <summary>A plugin type a pool holds, or, in the list of unplaced types, a native type this host offers that no pool
/// holds and that therefore does not run. <c>DisplayName</c> and <c>Instances</c> are empty for a type with no pooled
/// factory: an assignment of a type this host does not offer, and a native type that declares only workflow blocks, trigger
/// types or alert subscribers.</summary>
public sealed record PluginPoolTypeResponse(
    string PluginTypeId,
    string? DisplayName,
    IReadOnlyList<PluginPoolInstanceResponse> Instances);

/// <summary>An instance of a pooled type. <c>RunningPoolId</c> is the pool the running instance was started in and is
/// absent when it does not run; <c>MoveRefusal</c> is why the instance still runs in another pool than its type's.</summary>
public sealed record PluginPoolInstanceResponse(
    Guid InstanceId,
    string Name,
    bool Enabled,
    string? RunningPoolId,
    string? MoveRefusal);

/// <summary>Request body for creating a pool that connects from outside. An absent <c>RequiredProcesses</c> is 1.</summary>
public sealed record PluginPoolCreateRequest([StringLength(256)] string? Id, [StringLength(200)] string? Name, int? RequiredProcesses = null);

/// <summary>Request body for changing the required process count of a pool, 0 or 1.</summary>
public sealed record PluginPoolUpdateRequest(int? RequiredProcesses);

/// <summary>The created pool and its token. The token is shown here once and never again; it is left out of
/// <see cref="object.ToString"/>.</summary>
public sealed record PluginPoolCreatedResponse(PluginPoolResponse Pool, string Token)
{
    public override string ToString() => $"PluginPoolCreatedResponse {{ Pool = {Pool} }}";
}

/// <summary>A pool's new token after a rotation. The token is shown here once and never again; it is left out of
/// <see cref="object.ToString"/>.</summary>
public sealed record PluginPoolTokenResponse(string Token)
{
    public override string ToString() => nameof(PluginPoolTokenResponse);
}
