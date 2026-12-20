using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Reeve.Domain.Entities;

public sealed partial class PluginPool
{
    private PluginPool()
    {
    }

    public PluginPool(string id, string name, string tokenHash, DateTimeOffset createdAtUtc, int requiredProcesses = DefaultRequiredProcesses)
    {
        Id = RequireShape(id, nameof(id));
        Name = RequireName(name);
        TokenHash = RequireHash(tokenHash);
        CreatedAtUtc = createdAtUtc;
        RequiredProcesses = RequireProcesses(requiredProcesses, nameof(requiredProcesses));
    }

    public static PluginPool ForApplication(
        string id, string name, string tokenHash, string protectedToken, Guid applicationId, DateTimeOffset createdAtUtc)
    {
        var pool = new PluginPool(id, name, tokenHash, createdAtUtc)
        {
            ApplicationId = applicationId == Guid.Empty
                ? throw new ArgumentException("A pool's application id is required.", nameof(applicationId))
                : applicationId,
            ProtectedToken = RequireProtectedToken(protectedToken),
        };
        return pool;
    }

    public string Id { get; private set; } = null!;

    public string Name { get; private set; } = null!;

    public string TokenHash { get; private set; } = null!;

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public int RequiredProcesses { get; private set; } = DefaultRequiredProcesses;

    public int Replicas { get; private set; } = DefaultReplicas;

    public bool IsDefault { get; private set; }

    public Guid? ApplicationId { get; private set; }

    public string? ProtectedToken { get; private set; }

    public void MakeDefault() => IsDefault = true;

    public void ClearDefault() => IsDefault = false;

    public void ReplaceTokenHash(string tokenHash) => TokenHash = RequireHash(tokenHash);

    public void ReplaceToken(string tokenHash, string protectedToken)
    {
        if (ApplicationId is null)
        {
            throw new InvalidOperationException($"The pool '{Id}' is not deployed by Reeve, so it keeps no token of its own.");
        }

        TokenHash = RequireHash(tokenHash);
        ProtectedToken = RequireProtectedToken(protectedToken);
    }

    public void Rename(string name) => Name = RequireName(name);

    public void SetRequiredProcesses(int requiredProcesses) =>
        RequiredProcesses = RequireProcesses(requiredProcesses, nameof(requiredProcesses));

    public const int DefaultReplicas = 1;

    public const int MaxReplicas = 20;

    public const string ReplicasRuleText = "A pool's replica count is a whole number from 1 to 20.";

    public static bool IsReplicas(int count) => count is >= DefaultReplicas and <= MaxReplicas;

    public void SetReplicas(int replicas) =>
        Replicas = IsReplicas(replicas)
            ? replicas
            : throw new ArgumentOutOfRangeException(nameof(replicas), replicas, ReplicasRuleText);

    public const int DefaultRequiredProcesses = 1;

    public const int MaxRequiredProcesses = 1;

    public const string RequiredProcessesRuleText = "A pool's required process count is 0 (no alert when the pool is away) or 1.";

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

    private static string RequireProtectedToken(string protectedToken) =>
        string.IsNullOrWhiteSpace(protectedToken)
            ? throw new ArgumentException("A pool's protected token is required.", nameof(protectedToken))
            : protectedToken;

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
        PoolId = PluginPool.RequireShape(poolId, nameof(poolId));
        AssignedAtUtc = assignedAtUtc;
    }

    public string PluginTypeId { get; private set; } = null!;

    public string PoolId { get; private set; } = null!;

    public DateTimeOffset AssignedAtUtc { get; private set; }

    public void MoveTo(string poolId, DateTimeOffset nowUtc)
    {
        PoolId = PluginPool.RequireShape(poolId, nameof(poolId));
        AssignedAtUtc = nowUtc;
    }
}
