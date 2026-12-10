using System.Diagnostics.CodeAnalysis;
using Reeve.Contracts.Validation;

namespace Reeve.Infrastructure.Plugins.Pools;

public static class PoolNames
{
    private static readonly NoControlCharactersAttribute NoControlCharacters = new();

    public static bool TryNormalise(string? name, [NotNullWhen(true)] out string? normalised)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > PoolRequestRefusals.NameMaxLength || !NoControlCharacters.IsValid(trimmed))
        {
            normalised = null;
            return false;
        }

        normalised = trimmed;
        return true;
    }
}
