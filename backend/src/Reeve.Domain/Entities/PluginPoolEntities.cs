using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.Domain.Entities;

public sealed partial class PluginPool
{
    public const string ReservedId = "default";

    private PluginPool()
    {
    }

    public PluginPool(string id, string name, string tokenHash, DateTimeOffset createdAtUtc)
    {
        Id = RequireRowId(id, nameof(id));
        Name = RequireName(name);
        TokenHash = RequireHash(tokenHash);
        CreatedAtUtc = createdAtUtc;
    }

    public string Id { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public string TokenHash { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public void ReplaceTokenHash(string tokenHash) => TokenHash = RequireHash(tokenHash);

    public void Rename(string name) => Name = RequireName(name);

    public const string ShapeText = "A pool id is 1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a letter or digit.";

    public static bool HasShape([NotNullWhen(true)] string? id) => id is not null && PoolIdPattern().IsMatch(id);

    internal static string RequireShape(string id, string parameterName) =>
        HasShape(id)
            ? id
            : throw new ArgumentException(ShapeText, parameterName);

    private static string RequireName(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? throw new ArgumentException("Pool name is required.", nameof(name))
            : name.Trim();

    private static string RequireHash(string tokenHash) =>
        string.IsNullOrWhiteSpace(tokenHash)
            ? throw new ArgumentException("Pool token hash is required.", nameof(tokenHash))
            : tokenHash;

    private static string RequireRowId(string id, string parameterName) =>
        RequireShape(id, parameterName) is ReservedId
            ? throw new ArgumentException($"The pool id '{ReservedId}' is reserved for the default pool and has no row.", parameterName)
            : id;

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex PoolIdPattern();
}

public sealed class PluginPoolAssignment
{
    private PluginPoolAssignment()
    {
    }

    public PluginPoolAssignment(string pluginTypeId, string poolId, DateTimeOffset assignedAtUtc)
    {
        PluginTypeId = string.IsNullOrWhiteSpace(pluginTypeId)
            ? throw new ArgumentException("Plugin type id is required.", nameof(pluginTypeId))
            : pluginTypeId.Trim().ToLowerInvariant();
        PoolId = RequireAssignable(poolId, nameof(poolId));
        AssignedAtUtc = assignedAtUtc;
    }

    public string PluginTypeId { get; private set; } = null!;

    public string PoolId { get; private set; } = null!;

    public DateTimeOffset AssignedAtUtc { get; private set; }

    public void MoveTo(string poolId, DateTimeOffset nowUtc)
    {
        PoolId = RequireAssignable(poolId, nameof(poolId));
        AssignedAtUtc = nowUtc;
    }

    private static string RequireAssignable(string poolId, string parameterName) =>
        PluginPool.RequireShape(poolId, parameterName) is PluginPool.ReservedId
            ? throw new ArgumentException(
                $"A type is assigned to a pool with a row; no row means the pool '{PluginPool.ReservedId}'.", parameterName)
            : poolId;
}
