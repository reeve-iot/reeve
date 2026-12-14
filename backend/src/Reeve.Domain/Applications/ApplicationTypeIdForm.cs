using System.Text.RegularExpressions;

namespace Reeve.Domain.Applications;

public static partial class ApplicationTypeIdForm
{
    public const int MaxLength = 63;

    public const string Rule = "an application type id is lower-case letters, digits and single hyphens, at most 63 characters";

    public static bool IsCanonical(string? typeId)
        => typeId is not null && typeId.Length <= MaxLength && Pattern().IsMatch(typeId);

    public static string Require(string typeId, string paramName) =>
        IsCanonical(typeId)
            ? typeId
            : throw new ArgumentException($"Application type id '{typeId}' is not canonical: {Rule}.", paramName);

    [GeneratedRegex("^[a-z0-9](?:-?[a-z0-9]){0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
