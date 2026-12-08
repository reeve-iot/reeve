using System.ComponentModel.DataAnnotations;

namespace Reeve.Contracts;

/// <summary>A plugin pool as the operator sees it. <c>Connected</c> is whether a replica of the pool is attached now;
/// <c>Since</c>, <c>ReplicaId</c> and <c>Build</c> describe that replica and are absent when none is.</summary>
public sealed record PluginPoolResponse(
    string Id,
    string Name,
    bool ConnectsFromOutside,
    bool Connected,
    DateTimeOffset? Since,
    Guid? ReplicaId,
    string? Build);

/// <summary>Request body for creating a pool that connects from outside.</summary>
public sealed record PluginPoolCreateRequest([StringLength(256)] string? Id, [StringLength(200)] string? Name);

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
