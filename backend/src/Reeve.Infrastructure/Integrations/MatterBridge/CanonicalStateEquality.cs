using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.Integrations.MatterBridge;

internal static class CanonicalStateEquality
{
    public static bool AreSame(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> left,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !AreSame(value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreSame(CanonicalCapabilityStateValue? left, CanonicalCapabilityStateValue? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left with { Tokens = null } == right with { Tokens = null }
            && TokensAreSame(left.Tokens, right.Tokens);
    }

    private static bool TokensAreSame(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.SequenceEqual(right, StringComparer.Ordinal);
    }
}
