using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.Domain.Entities;

public sealed partial class PluginPool
{
    public const string ReservedId = "default";

    private PluginPool()
    {
    }

    public PluginPool(string id, string name, string tokenHash, DateTimeOffset createdAtUtc, int requiredProcesses = DefaultRequiredProcesses)
    {
        Id = RequireRowId(id, nameof(id));
        Name = RequireName(name);
        TokenHash = RequireHash(tokenHash);
        CreatedAtUtc = createdAtUtc;
        RequiredProcesses = RequireProcesses(requiredProcesses, nameof(requiredProcesses));
    }

    public string Id { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public string TokenHash { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public int RequiredProcesses { get; private set; } = DefaultRequiredProcesses;

    public void ReplaceTokenHash(string tokenHash) => TokenHash = RequireHash(tokenHash);

    public void Rename(string name) => Name = RequireName(name);

    public void SetRequiredProcesses(int requiredProcesses) =>
        RequiredProcesses = RequireProcesses(requiredProcesses, nameof(requiredProcesses));

    public const int DefaultRequiredProcesses = 1;

    public const int MaxRequiredProcesses = 1;

    public const string RequiredProcessesRuleText = "A pool's required process count is 0 (no alert when a pool that connects to a clustered backend is away) or 1.";

    public static bool IsRequiredProcesses(int count) => count is >= 0 and <= MaxRequiredProcesses;

    public const string ShapeText = "A pool id is 1 to 63 characters of lowercase letters, digits and hyphens, beginning and ending with a letter or digit.";

    public static bool HasShape([NotNullWhen(true)] string? id) => id is not null && PoolIdPattern().IsMatch(id);

    internal static string RequireShape(string id, string parameterName) =>
        HasShape(id)
            ? id
            : throw new ArgumentException(ShapeText, parameterName);

    private static int RequireProcesses(int count, string parameterName) =>
        IsRequiredProcesses(count)
            ? count
            : throw new ArgumentOutOfRangeException(parameterName, count, RequiredProcessesRuleText);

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
        PluginTypeId = PluginTypeIdForm.Require(pluginTypeId, nameof(pluginTypeId));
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
