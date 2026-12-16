namespace Reeve.Infrastructure.Applications;

public static class ApplicationParameterRules
{
    public static string? Refusal(string? typeId, IReadOnlyDictionary<string, string?> values)
        => string.Equals(typeId, MediaPlaneApplication.TypeId, StringComparison.Ordinal)
            ? MediaPlaneParameterRules.Refusal(values)
            : null;
}
